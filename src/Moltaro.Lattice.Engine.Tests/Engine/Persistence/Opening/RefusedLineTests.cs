using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening;

// The engine checks the line of leaderships that an open gives it (LatticePersistenceHead.Leaderships) before it relies on
// it: a provider that broke the rule could make two leaderships one, or let a position of lost data pass.
public sealed class RefusedLineTests
{
    // Two masters wrote one piece each, so that this open is given three entries, and the test spoils them.
    [Theory(Skip = NotBuiltYet.Leadership)]
    [InlineData("another random half than the one given")]
    [InlineData("no entry")]
    [InlineData("a number equal to the one before")]
    [InlineData("a number below the one before")]
    [InlineData("a start equal to the one before")]
    [InlineData("a start below the one before")]
    [InlineData("a first number of 0")]
    [InlineData("a last start that is not the sequence of the head")]
    public async Task A_provider_that_gives_a_line_the_contract_forbids_is_refused_and_its_store_released(string damage)
    {
        var (store, _) = await FailoverNodes.LedByAsync(2);
        store.GivenHead = head => head with { Leaderships = Spoiled(head.Leaderships.ToArray(), damage) };

        await ExpectRefusedAsync(store);
    }

    // The line of the store is as long as it may be, and the provider gives the entry it dropped with it.
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task A_provider_that_gives_1001_leaderships_is_refused_and_its_store_released()
    {
        var (store, _) = await FailoverNodes.LedByAsync(FailoverNodes.LongestLine);
        var dropped = store.Head.Leaderships.Span[0];
        store.GivenHead = head => head with { Leaderships = head.Leaderships.ToArray().Prepend(dropped).ToArray() };

        await ExpectRefusedAsync(store);
    }

    private static async Task ExpectRefusedAsync(ControlledProvider store)
    {
        await using var master = EngineDatabase.Create(store.Options(), new EngineTestInputs { DisableBackgroundMaintenance = true });

        var refused = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        Assert.True(store.Released);
    }

    private static LatticePersistenceLeadership[] Spoiled(LatticePersistenceLeadership[] line, string damage)
    {
        Assert.Equal(3, line.Length);
        switch (damage)
        {
            case "another random half than the one given":
                line[2] = line[2] with { Number = line[2].Number ^ 1 };
                return line;
            case "no entry":
                return [];
            case "a number equal to the one before":
                line[1] = line[1] with { Number = line[0].Number };
                return line;
            case "a number below the one before":
                line[1] = line[1] with { Number = line[0].Number - 1 };
                return line;
            case "a start equal to the one before":
                line[1] = line[1] with { StartSequence = line[0].StartSequence };
                return line;
            case "a start below the one before":
                line[1] = line[1] with { StartSequence = line[2].StartSequence + 1 };
                return line;
            case "a first number of 0":
                line[0] = line[0] with { Number = 0 };
                return line;
            case "a last start that is not the sequence of the head":
                line[2] = line[2] with { StartSequence = line[2].StartSequence + 1 };
                return line;
            default:
                throw new ArgumentOutOfRangeException(nameof(damage), damage, "No such damage.");
        }
    }
}
