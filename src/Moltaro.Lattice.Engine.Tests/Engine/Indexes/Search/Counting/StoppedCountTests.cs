using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting;

// A count goes over its matches in rounds, as every step of a search does (docs/design/ordered-index.md, "How a range is
// walked", 7). While it is inside one of them the database closes or faults, or its time is spent: it fails within a round and
// gives no number, and a close is not held up by the matches that are left.
public sealed class StoppedCountTests
{
    private const int StoppedAt = 20;

    public static TheoryData<string, string, bool> Cases =>
        new MatrixTheoryData<string, string, bool>(["close", "fault", "time"], ["the full key", "a set", "every tag"], [false, true]);

    // With the condition every item is rejected, so that the count remembers none.
    [Theory(Skip = BeginningsAndCounts.SkipReason)]
    [MemberData(nameof(Cases))]
    public async Task Count_over_many_rounds_fails_within_one_round_when_the_database_or_its_time_ends(string end, string by, bool withCondition)
    {
        // In ticks of Stopwatch.
        var now = 0L;
        await using var database = await ItemSchema.OpenAsync(
            [.. ItemSchema.Items(4 * EntityTable.EntriesPerRound), Item.Of(50_000, ItemSchema.Others)],
            timeLimit: end == "time" ? TimeSpan.FromSeconds(1) : null,
            timestamps: () => Volatile.Read(ref now));
        var items = database.Set<Item>();
        var (index, key) = ItemSchema.SearchBy(by);
        LatticeIndexCondition<Item>[] conditions = withCondition ? [items.Index("ByNumber").Condition(IndexKey.Equal(ItemSchema.Others))] : [];
        Task? closing = null;
        var taken = 0;

        // The database itself arms nothing once it is closed.
        var epochs = database.Epochs;
        epochs.ArmReadSwitch(Take);

        var failure = await Record.ExceptionAsync(() => OwnThread.Run(() => items.Index(index).Count(key, conditions)).WaitAsync(TestWait.Bound));

        Assert.True(failure is not null, $"The count ended after {taken} roots as if nothing had happened at the root {StoppedAt}.");

        if (end == "close")
        {
            Assert.IsType<ObjectDisposedException>(failure, exactMatch: false);
        }
        else
        {
            var refusal = Assert.IsType<LatticeException>(failure);

            Assert.Equal(end == "fault" ? (LatticeErrorEnum.Unavailable, null) : (LatticeErrorEnum.ReadLimitExceeded, LatticeLimitEnum.ReadTime), (refusal.Error, refusal.Limit));
        }

        Assert.InRange(taken, StoppedAt, StoppedAt + EntityTable.EntriesPerRound);

        if (closing is not null)
        {
            await closing.WaitAsync(TestWait.Bound);
        }

        // On the thread of the count, inside the protection of reads.
        void Take(RootHandle root)
        {
            if (++taken == StoppedAt)
            {
                Stop();
            }

            epochs.ArmReadSwitch(Take);
        }

        void Stop()
        {
            switch (end)
            {
                case "close":
                    closing = OwnThread.Run(() => database.CloseAsync().AsTask());
                    Assert.True(SpinWait.SpinUntil(() => database.State == LatticeDatabaseStateEnum.Closed, TestWait.Bound));
                    break;
                case "fault":
                    database.ArmFault(EngineFaultPointEnum.BeforePublication);
                    Assert.NotNull(Record.ExceptionAsync(() => OwnThread.Run(() => items.DeleteAsync(50_000L).AsTask()).WaitAsync(TestWait.Bound)).GetAwaiter().GetResult());
                    Assert.Equal(LatticeDatabaseStateEnum.Faulted, database.State);
                    break;
                default:
                    Volatile.Write(ref now, 2 * Stopwatch.Frequency);
                    break;
            }
        }
    }
}
