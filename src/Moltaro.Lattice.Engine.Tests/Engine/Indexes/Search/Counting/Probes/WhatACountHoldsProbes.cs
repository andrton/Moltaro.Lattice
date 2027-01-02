using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting.Probes;

// What counts hold of the database while they run and leave behind, also when a read limit or a close ends them: the protection of
// reads for one round at a time (docs/design/ordered-index.md, "How a range is walked", 7) and nothing afterwards.
// LATTICE_PROBE_ROUNDS and LATTICE_PROBE_FIRST_SEED give a long run or another one.
public sealed class WhatACountHoldsProbes(ITestOutputHelper output)
{
    private static readonly int Rounds = LongRun.Number("LATTICE_PROBE_ROUNDS", 6);

    private static readonly int Seed = LongRun.Number("LATTICE_PROBE_FIRST_SEED", 1);

    [Fact]
    public async Task Counts_that_a_limit_or_a_close_ends_give_back_all_they_held()
    {
        var (answers, refused) = (0, 0);

        for (var seed = Seed; seed < Seed + Rounds; seed++)
        {
            var round = await CountUnderLimitsAsync(seed);
            (answers, refused) = (answers + round.Answers, refused + round.Refused);
        }

        output.WriteLine($"Seeds {Seed} to {Seed + Rounds - 1}: {answers} answers and {refused} refusals by a limit.");
        Assert.True(answers > 0 && refused > 0, "The limits refused nothing or everything, which says too little.");
    }

    // At a root of a count a write replaces an entity that the count has nothing to do with. What it replaced cannot be freed while the
    // count is inside the round of that root, and has to be at the first root of the next one.
    [Fact]
    public async Task Count_leaves_the_protection_of_reads_after_no_more_roots_than_a_round_has()
    {
        var (said, longest) = (0, 0);

        for (var seed = Seed; seed < Seed + Rounds; seed++)
        {
            var random = new Random(seed);
            await using var database = await EngineMaster.OpenWithoutMaintenanceAsync(CountedSchema.Schema);
            var entities = new CountedEntities(database, 500);
            await entities.InsertAsync(_ => Task.CompletedTask);
            await InsertManyWordsAsync(database, firstId: entities.Count);
            await ReloadSchema.WriteNoteAsync(database, 1);

            for (var question = 1; question <= 12; question++)
            {
                var (count, what) = Counting(database, random);
                var held = await HeldRootsAsync(database, count, target: random.Next(1, 500), $"Seed {seed}, question {question}, {what}");
                (said, longest) = (said + (held > 0 ? 1 : 0), Math.Max(longest, held));
            }
        }

        output.WriteLine($"Seeds {Seed} to {Seed + Rounds - 1}: what was retired inside {said} counts came back while they ran, after {longest} roots at most.");
        Assert.True(said > Rounds, "Too few counts went on after the write to say much.");
    }

    private async Task<(int Answers, int Refused)> CountUnderLimitsAsync(int seed)
    {
        var random = new Random(seed);
        var allocator = new CountingNativeAllocator();
        long? memoryLimit = random.Next(4) switch { 0 => null, 1 => random.Next(1, 300), _ => random.Next(300, 40_000) };
        TimeSpan? timeLimit = memoryLimit is null || random.Next(3) == 0 ? TimeSpan.FromSeconds(1) : null;
        var (now, step) = (0L, Stopwatch.Frequency / random.Next(2, 60));
        var database = EngineDatabase.Create(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = CountedSchema.Schema,
                MemoryLimit = 256L * 1024 * 1024,
                ReadMemoryLimit = memoryLimit,
                ReadTimeLimit = timeLimit,
            },
            new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true, ReadTimestamps = () => Interlocked.Add(ref now, step) });
        await database.OpenAsync();
        await using var closing = new ClosedInTime(database);
        var entities = new CountedEntities(database, random.Next(20, 500));
        await entities.InsertAsync(_ => Task.CompletedTask);
        var what = $"Seed {seed}, memory limit {memoryLimit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, {(timeLimit is null ? "no time limit" : $"{Stopwatch.Frequency / step} looks at the clock")}";
        List<CountingReader> readers = [.. Enumerable.Range(0, 4).Select(reader => new CountingReader(entities, database, $"{what}, reader {reader}", isMaster: true, IsOfALimit, new Random((seed * 100) + reader)))];

        // One after the other, each with a write after it, whose old state nobody holds.
        for (var question = 0; question < 40; question++)
        {
            readers[question % readers.Count].Ask();
            entities.Write(question % CountedEntities.Writers, random);
            ExpectNothingHeld("after one count");
        }

        // Beside each other and beside the writers.
        var goal = readers.Sum(reader => reader.Answers + reader.Refused) + 200;
        await ProbeThreads.RunAsync(
            output,
            () => readers.Sum(reader => reader.Answers + reader.Refused) >= goal,
            [
                .. readers.Select(reader => ((Action)reader.Ask, (Func<string>)(() => reader.At))),
                .. Enumerable.Range(0, CountedEntities.Writers).Select(writer =>
                {
                    var own = new Random((seed * 1_000) + writer);

                    return ((Action)(() => entities.Write(writer, own)), (Func<string>)(() => $"the writer {writer}"));
                }),
            ]);
        ExpectNothingHeld("after the counts beside writers");

        var counting = Task.WhenAll(readers.Select(reader => OwnThread.Run(() => AskUntilClosed(reader))));
        await Task.Delay(random.Next(20));
        await database.CloseAsync().AsTask().WaitAsync(TestWait.Bound);
        await counting.WaitAsync(TestWait.Bound);
        allocator.ExpectEverythingReturned();

        return (readers.Sum(reader => reader.Answers), readers.Sum(reader => reader.Refused));

        bool IsOfALimit(LatticeException refusal) => refusal.Error == LatticeErrorEnum.ReadLimitExceeded
            && ((refusal.Limit == LatticeLimitEnum.ReadMemory && memoryLimit is not null) || (refusal.Limit == LatticeLimitEnum.ReadTime && timeLimit is not null));

        void ExpectNothingHeld(string when)
        {
            database.DrainRetired();
            var retired = database.Counters.Arena.RetiredBytes;

            if (retired != 0)
            {
                // Said here as well: the close after it waits for the read that left its protection behind, and fails in turn.
                var said = $"{what}, {when}: {retired} bytes stay retired, with no read inside. {string.Join("; ", readers.Select(reader => reader.At))}";
                output.WriteLine(said);
                Assert.Fail(said);
            }

            HeldInventory.ExpectAtRest(database, allocator);
        }

        static void AskUntilClosed(CountingReader reader)
        {
            try
            {
                while (true)
                {
                    reader.Ask();
                }
            }
            catch (ObjectDisposedException)
            {
                // The close ended it.
            }
        }
    }

    // A count with its number, over many entities, over a few that have very many words, or over those with a condition that none meets.
    private static (Func<int> Count, string What) Counting(EngineDatabase database, Random random)
    {
        var counted = database.Set(CountedSchema.EntityType);

        return random.Next(5) switch
        {
            0 => (() => counted.Index("ByPlace").Count(IndexKey.StartsWith("row")), "places that begin so"),
            1 => (() => counted.Index("ByKindAndPlace").Count(IndexKey.In<int>([0, 1, 2]).ThenStartsWith("row ")), "places that begin so after a set of kinds"),
            2 => (() => counted.Index("ByWord").Count(IndexKey.StartsWith("MANY")), "very many words of a few entities"),
            3 => (() => counted.Index("ByWord").Count(IndexKey.StartsWith("many"), counted.Index("ByPlace").Condition(IndexKey.StartsWith("nowhere"))), "the same, each rejected by a condition"),
            _ => (() => counted.Index("ByPlace").Count(IndexKey.All, counted.Index("ByWord").Condition(IndexKey.StartsWith("nothing"))), "every place, each entity rejected by its words"),
        };
    }

    // Entities whose words stand between those of each other in the index.
    private static async Task InsertManyWordsAsync(EngineDatabase database, int firstId)
    {
        const int Entities = 4;
        var type = database.Set(CountedSchema.EntityType).EntityType;

        for (var number = 0; number < Entities; number++)
        {
            await database.Set(CountedSchema.EntityType).InsertAsync(new LatticeRecord(type)
            {
                ["Key"] = CountedSchema.KeyOf(firstId + number, 0),
                ["Version"] = 0,
                ["Kind"] = 0,
                ["Place"] = CountedSchema.Places[0],
                ["Code"] = null,
                ["Words"] = Enumerable.Range(0, 400).Select(word => $"many {(word * Entities) + number:D5}").ToList(),
            });
        }
    }

    // How many roots the count took from the write to the one where nothing was held any more; 0 when it ended before.
    private static async Task<int> HeldRootsAsync(EngineDatabase database, Func<int> count, int target, string what)
    {
        var expected = count();
        var (roots, after) = (0, 0);
        database.ArmReadSwitch(Take);

        var counted = await OwnThread.Run(count).WaitAsync(TestWait.Bound);

        // The switch is armed still: this read takes it away.
        roots = int.MinValue;
        Assert.NotNull(database.Set("Note").Get(1L));
        Assert.True(counted == expected, $"{what}: counted {counted}, and {expected} before.");
        Assert.True(RetiredAfterADrain() == 0, $"{what}: something stays retired after the count.");

        return after;

        // On the thread of the count, inside the protection of reads.
        void Take(RootHandle root)
        {
            roots++;

            if (roots == target)
            {
                Assert.True(OwnThread.Run(() => WriteAndDrainAsync()).WaitAsync(TestWait.Bound).GetAwaiter().GetResult() > 0, $"{what}: nothing is held at the root {roots}, inside a round.");
            }
            else if (roots > target && after == 0)
            {
                var retired = OwnThread.Run(RetiredAfterADrain).WaitAsync(TestWait.Bound).GetAwaiter().GetResult();
                after = retired == 0 ? roots - target : 0;
                Assert.True(retired == 0 || roots - target < EntityTable.EntriesPerRound, $"{what}: {retired} bytes are held still, {roots - target} roots after the write.");
            }

            if (roots > 0)
            {
                database.ArmReadSwitch(Take);
            }
        }

        async Task<long> WriteAndDrainAsync()
        {
            await database.Set("Note").ReplaceAsync(new LatticeRecord(database.Set("Note").EntityType) { ["Id"] = 1L, ["Text"] = $"{what} {target}" });

            return RetiredAfterADrain();
        }

        long RetiredAfterADrain()
        {
            database.DrainRetired();

            return database.Counters.Arena.RetiredBytes;
        }
    }
}
