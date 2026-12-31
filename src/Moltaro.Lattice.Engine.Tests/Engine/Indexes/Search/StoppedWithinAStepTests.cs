using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// One step of a search goes over entities it does not return, by a set over a value whose only entity has just left it, with a
// condition over more than one round of entities the condition rejects, and meanwhile the database closes or faults or the
// time of the read is spent. The step looks at both anew at the next value and the next round, so it fails: neither the entity
// there, nor an end, a short page or an answer about more comes in its place. All of it happens at a root the step takes
// (EngineDatabase.ArmReadSwitch), and the time is that of a clock the test moves (EngineTestInputs.ReadTimestamps).
public sealed class StoppedWithinAStepTests
{
    public static TheoryData<string, string, bool> Cases => new MatrixTheoryData<string, string, bool>(
        ["close", "fault", "time"], ["lazy", "with options", "in reverse", "look for more"], [false, true]);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Step_that_goes_on_to_the_next_value_or_round_fails_when_the_database_or_its_time_ended_meanwhile(string end, string form, bool withCondition)
    {
        // In ticks of Stopwatch.
        var now = 0L;
        await using var database = EngineDatabase.Create(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = IndexSchema.Utf8,
                ReadTimeLimit = end == "time" ? TimeSpan.FromSeconds(1) : null,
            },
            new EngineTestInputs { ReadTimestamps = () => Volatile.Read(ref now) });
        await database.OpenAsync();
        var counted = database.Set<IndexSchema.Counted>();

        for (var id = 1; id <= 3; id++)
        {
            await counted.InsertAsync(new IndexSchema.Counted { Id = id, Number = id });
        }

        // Beyond the numbers 1 to 3, and rejected as the entity that leaves is: the condition holds for the first entity alone,
        // which only the look for more returns before it is stopped.
        for (var id = 1; withCondition && id <= 2 * EntityTable.EntriesPerRound; id++)
        {
            await counted.InsertAsync(new IndexSchema.Counted { Id = 100 + id, Number = 100 });
        }

        var byNumber = counted.Index("ByNumber");
        var key = withCondition ? IndexKey.All : IndexKey.In<long>([3, 1, 2]);
        LatticeIndexCondition<IndexSchema.Counted>[] conditions = withCondition ? [byNumber.Condition(IndexKey.Equal(1L))] : [];
        var steps = byNumber.Find(key, conditions).GetEnumerator();
        Task? closing = null;
        var stopped = 0;

        // The look for more meets the second entity after the page of one has the first; every other form is stopped at the
        // first one it meets.
        long leaves = form == "in reverse" ? 3 : 1;

        if (form == "look for more")
        {
            leaves = 2;
            RootHandle? first = null;
            database.ArmReadSwitch(StopAtTheSecond);

            // A step can take one root twice, once more after it made room.
            void StopAtTheSecond(RootHandle root)
            {
                if ((first ??= root) == root)
                {
                    database.ArmReadSwitch(StopAtTheSecond);
                }
                else
                {
                    Stop();
                }
            }
        }
        else
        {
            database.ArmReadSwitch(_ => Stop());
        }

        var failure = await Record.ExceptionAsync(() => OwnThread.Run(() => Search()).WaitAsync(TestWait.Bound));

        Assert.Equal(1, stopped);
        Expect(failure);

        if (form == "lazy")
        {
            Expect(Record.Exception(() => steps.MoveNext()));
            Expect(Record.Exception(() => steps.MoveNext()));
        }

        steps.Dispose();

        if (closing is not null)
        {
            await closing.WaitAsync(TestWait.Bound);
        }

        void Search() => _ = form switch
        {
            "lazy" => steps.MoveNext(),
            "with options" => byNumber.Find(key, new LatticeFindOptions(), conditions).HasMore,
            "in reverse" => byNumber.Find(key, new LatticeFindOptions { Reverse = true }, conditions).HasMore,
            _ => byNumber.Find(key, new LatticeFindOptions { Limit = 1 }, conditions).HasMore,
        };

        // On the thread of the search, inside the protection of reads.
        void Stop()
        {
            stopped++;
            Assert.Null(Write(9));

            switch (end)
            {
                case "close":
                    closing = OwnThread.Run(() => database.CloseAsync().AsTask());
                    Assert.True(SpinWait.SpinUntil(() => database.State == LatticeDatabaseStateEnum.Closed, TestWait.Bound));
                    break;
                case "fault":
                    database.ArmFault(EngineFaultPointEnum.BeforePublication);
                    Assert.NotNull(Write(8));
                    Assert.Equal(LatticeDatabaseStateEnum.Faulted, database.State);
                    break;
                default:
                    Volatile.Write(ref now, 2 * Stopwatch.Frequency);
                    break;
            }
        }

        // Writes the entity that leaves on a thread of its own; what the write failed with.
        Exception? Write(long number) => Record.ExceptionAsync(() =>
            OwnThread.Run(() => counted.ReplaceAsync(new IndexSchema.Counted { Id = leaves, Number = number }).AsTask()).WaitAsync(TestWait.Bound)).GetAwaiter().GetResult();

        void Expect(Exception? found)
        {
            if (end == "close")
            {
                Assert.IsType<ObjectDisposedException>(found, exactMatch: false);

                return;
            }

            var refusal = Assert.IsType<LatticeException>(found);
            Assert.Equal(end == "fault" ? LatticeErrorEnum.Unavailable : LatticeErrorEnum.ReadLimitExceeded, refusal.Error);
            Assert.Equal(end == "fault" ? null : LatticeLimitEnum.ReadTime, refusal.Limit);
        }
    }
}
