using System.Diagnostics;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting.Probes;

// Counts by random keys and conditions while several writers move the entities on, delete and create them again and hand unique
// values over in batches, on a master, on a child that follows and on one that loads again. LATTICE_PROBE_SECONDS,
// LATTICE_PROBE_RELOADS, LATTICE_PROBE_ENTITIES and LATTICE_PROBE_FIRST_SEED give a long run or another one.
public sealed class CountsBesideWritersProbes(ITestOutputHelper output)
{
    private static readonly int Seconds = LongRun.Number("LATTICE_PROBE_SECONDS", 4);

    private static readonly int Reloads = LongRun.Number("LATTICE_PROBE_RELOADS", 2);

    // Of each writer.
    private static readonly int OfEachWriter = LongRun.Number("LATTICE_PROBE_ENTITIES", 400);

    private static readonly int Seed = LongRun.Number("LATTICE_PROBE_FIRST_SEED", 1);

    [Fact]
    public async Task Count_beside_several_writers_lies_between_what_matched_all_the_time_and_what_matched_at_some_time()
    {
        var master = await ReplicationNodes.OpenMasterAsync(CountedSchema.Schema, new EngineTestInputs { DisableBackgroundMaintenance = true });
        await using var closing = new ClosedInTime(master);
        var entities = new CountedEntities(master, OfEachWriter);
        await entities.InsertAsync(_ => Task.CompletedTask);
        var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { DisableBackgroundMaintenance = true });
        await using var closingChild = new ClosedInTime(child);
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);
        List<CountingReader> readers = [.. Enumerable.Range(0, 5).Select(reader => ReaderOf(entities, reader < 3 ? master : child, reader, isMaster: reader < 3, _ => false))];
        var watch = Stopwatch.StartNew();

        await ProbeThreads.RunAsync(
            output,
            () => watch.Elapsed > TimeSpan.FromSeconds(Seconds),
            [.. StepsOf(readers), .. WritersOf(entities, pause: 0), (() => Compact(master), () => "the compaction of the master"), (() => Compact(child), () => "the compaction of the child")]);

        await child.WaitForPositionAsync(master.Position, TestWait.Bound);
        AskAtRest(readers);
        Report(entities, readers);

        // With a rest after some turns, in which the writers have the lock that each turn takes.
        static void Compact(EngineDatabase node)
        {
            for (var turn = 0; turn < 8; turn++)
            {
                node.TryRunMaintenanceTurn();
            }

            Thread.Sleep(1);
        }
    }

    [Fact]
    public async Task Count_on_a_child_that_loads_again_is_of_one_load_or_is_refused()
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Schema = CountedSchema.Schema, DuringEachReload = _ => Task.CompletedTask });
        var entities = new CountedEntities(nodes.Master, Math.Min(OfEachWriter, 200));
        await entities.InsertAsync(position => nodes.Child.WaitForPositionAsync(position, TestWait.Bound).AsTask());
        List<CountingReader> readers = [.. Enumerable.Range(0, 4).Select(reader => ReaderOf(entities, nodes.Child, reader, isMaster: false, refusal => refusal.Error == LatticeErrorEnum.Unavailable))];

        for (var reload = 1; reload <= Reloads; reload++)
        {
            var loaded = false;
            var published = nodes.StepsAt(ReloadStepEnum.Published);
            var threads = ProbeThreads.RunAsync(output, () => Volatile.Read(ref loaded), [.. StepsOf(readers), .. WritersOf(entities, pause: 10)]);

            try
            {
                await nodes.LoseTooMuchAsync();
                await nodes.StepAsync(ReloadStepEnum.Published, published + 1);

                // The readers go on for a while with what the child has loaded.
                var answers = readers.Sum(reader => reader.Answers);
                await Eventually.HoldsAsync(() => threads.IsCompleted || readers.Sum(reader => reader.Answers) > answers + 60, $"Seed {Seed}: the readers have no answers after the reload {reload}.");
            }
            finally
            {
                Volatile.Write(ref loaded, true);
                await threads;
            }

            await nodes.ReloadedAsync(published + 1);
            AskAtRest(readers);

            // No count that was cut off keeps anything of the load that ended.
            await Eventually.HoldsAsync(() =>
            {
                nodes.Child.DrainRetired();

                return nodes.Child.Counters.Arena.RetiredBytes == 0;
            }, $"Seed {Seed}: after the reload {reload} the child does not give back what it retired, with no read inside.");
        }

        Report(entities, readers);
    }

    private static CountingReader ReaderOf(CountedEntities entities, EngineDatabase node, int reader, bool isMaster, Func<LatticeException, bool> isExpected) =>
        new(entities, node, $"Seed {Seed}, reader {reader} on the {(isMaster ? "master" : "child")}", isMaster, isExpected, new Random((Seed * 100) + reader));

    private static IEnumerable<(Action Step, Func<string> At)> StepsOf(List<CountingReader> readers) =>
        readers.Select(reader => ((Action)reader.Ask, (Func<string>)(() => reader.At)));

    private static IEnumerable<(Action Step, Func<string> At)> WritersOf(CountedEntities entities, int pause) =>
        Enumerable.Range(0, CountedEntities.Writers).Select(writer =>
        {
            var random = new Random((Seed * 1_000) + writer + (entities.Written * 7));

            return ((Action)(() =>
            {
                entities.Write(writer, random);

                if (pause > 0)
                {
                    Thread.Sleep(pause);
                }
            }), (Func<string>)(() => $"the writer {writer}"));
        });

    // With nothing written both bounds are one number.
    private static void AskAtRest(List<CountingReader> readers)
    {
        foreach (var reader in readers)
        {
            for (var question = 0; question < 15; question++)
            {
                reader.Ask();
            }
        }
    }

    private void Report(CountedEntities entities, List<CountingReader> readers)
    {
        output.WriteLine($"Seed {Seed}: {entities.Written} writes; {string.Join(" + ", readers.Select(reader => reader.Answers))} answers, {readers.Sum(reader => reader.Refused)} refused; {readers.Sum(reader => reader.Promised)} entities had to be counted, and {readers.Sum(reader => reader.Changed)} changed during a count.");
        Assert.All(readers, reader => Assert.True(reader is { Promised: > 0, Changed: > 0 }, $"{reader.Name}: {reader.Promised} entities had to be counted and {reader.Changed} changed meanwhile, which says too little."));
    }
}
