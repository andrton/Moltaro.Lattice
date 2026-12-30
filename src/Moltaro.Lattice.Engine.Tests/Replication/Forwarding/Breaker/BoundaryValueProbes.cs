using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding.Breaker;

// The check of forwarded values refuses only what no write could store: a value at a bound of its type, written on
// a real child, is executed by a durable master on a field under an ordered index and on one under none, and the
// master reopens with it (ValuedRoot).
public sealed class BoundaryValueProbes
{
    private static IEnumerable<(string Case, string Type, object Value)> Cases()
    {
        yield return ("the largest Decimal", "Decimal", decimal.MaxValue);
        yield return ("the smallest Decimal", "Decimal", decimal.MinValue);
        yield return ("a Decimal of scale 28", "Decimal", new decimal(1, 0, 0, false, 28));
        yield return ("a negative zero Decimal of scale 28", "Decimal", new decimal(0, 0, 0, true, 28));
        yield return ("the first instant", "DateTimeOffset", DateTimeOffset.MinValue);
        yield return ("the last instant", "DateTimeOffset", DateTimeOffset.MaxValue);
        yield return ("the first date", "DateOnly", DateOnly.MinValue);
        yield return ("the last date", "DateOnly", DateOnly.MaxValue);
        yield return ("midnight", "TimeOnly", TimeOnly.MinValue);
        yield return ("the last time of day", "TimeOnly", TimeOnly.MaxValue);
        yield return ("false", "Boolean", false);
        yield return ("the first member", "Enum", (byte)1);
    }

    [Fact]
    public async Task Values_at_the_bounds_of_their_types_written_on_a_child_are_executed_and_a_durable_master_reopens_with_them()
    {
        var provider = new ControlledProvider();
        var cases = Cases().ToList();
        await using (var master = await OpenAsync(provider))
        {
            await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
            var valued = child.Set("Valued");
            foreach (var (name, type, value) in cases)
            {
                var record = ValuedRoot.Record(valued.EntityType, name);
                record["Indexed" + type] = value;
                record["Plain" + type] = value;

                var failure = await Record.ExceptionAsync(() => valued.InsertAsync(record).AsTask().WaitAsync(Bound));

                Assert.True(failure is null, $"The insert of {name} on a child failed: {failure}");
                Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            }

            ExpectHeld(master, cases);
        }

        await using var reopened = await OpenAsync(provider);
        ExpectHeld(reopened, cases);
    }

    private static void ExpectHeld(EngineDatabase master, List<(string Case, string Type, object Value)> cases)
    {
        var valued = master.Set("Valued");
        foreach (var (name, type, value) in cases)
        {
            Assert.True(valued.TryGet(name, out var record, out _), $"The master does not hold {name}.");
            Assert.Equal(value, record!["Indexed" + type]);
            Assert.Equal(value, record["Plain" + type]);
        }
    }

    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = ValuedRoot.Schema,
            OpenTimeout = Bound,
            ListenUri = LoopbackAddresses.NextListenUri(),
        }, new EngineTestInputs { DisableBackgroundMaintenance = true });

        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask().WaitAsync(Bound));
        return master;
    }
}
