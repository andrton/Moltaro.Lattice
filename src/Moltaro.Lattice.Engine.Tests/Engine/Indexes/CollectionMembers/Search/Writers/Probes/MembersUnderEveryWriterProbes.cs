using System.Diagnostics;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// Random searches of every form over indexes of members while several writers, compaction and a load of a child change what
// they walk over. LATTICE_PROBE_SECONDS, LATTICE_PROBE_RELOADS and LATTICE_PROBE_FIRST_SEED give a long run or another one.
public sealed class MembersUnderEveryWriterProbes(ITestOutputHelper output)
{
    private static readonly int Seconds = LongRun.Number("LATTICE_PROBE_SECONDS", 4);

    private static readonly int Reloads = LongRun.Number("LATTICE_PROBE_RELOADS", 3);

    private static readonly int Seed = LongRun.Number("LATTICE_PROBE_FIRST_SEED", 1);

    [Fact]
    public async Task Searches_of_every_form_beside_several_writers_and_compaction_answer_as_promised_on_a_master_and_its_child()
    {
        var (turns, candidates, moved) = (0L, 0L, 0L);
        var master = await ReplicationNodes.OpenMasterAsync(MovingSchema.Schema, Inputs());
        await using var closing = new ClosedInTime(master);
        var moving = new MovingEntities(master);
        var ballast = new Ballast(master, new Random(Seed));
        ballast.Fill();
        await moving.InsertAsync(() => Task.CompletedTask);
        ballast.Empty();
        var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, Inputs());
        await using var closingChild = new ClosedInTime(child);
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);
        var readers = Enumerable.Range(0, 5)
            .Select(reader => new MovingReader(moving, reader < 3 ? master : child, $"Seed {Seed}, reader {reader} on the {(reader < 3 ? "master" : "child")}", isMaster: reader < 3, loadsAgain: false, new Random((Seed * 100) + reader)))
            .ToList();
        var watch = Stopwatch.StartNew();

        await ProbeThreads.RunAsync(
            output,
            () => watch.Elapsed > TimeSpan.FromSeconds(Seconds) && (Interlocked.Read(ref moved) > 0 || watch.Elapsed > TestWait.Bound),
            [
                .. readers.Select(reader => ((Action)reader.Read, (Func<string>)(() => reader.At))),
                .. Writers(moving, waves: true, pause: 0),
                (() => Compact(master), () => "the compaction of the master"),
                (() => Compact(child), () => "the compaction of the child"),
                (ChangeBallast, () => "the ballast"),
            ]);

        Report(moving, readers);
        output.WriteLine($"{moved} bytes moved by compaction, in {turns} turns that looked at {candidates} blocks.");
        Assert.All(readers, reader => Assert.True(reader.Promised > 0, $"{reader.Name} had no answer in which an entity had to come."));
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);
        Expect(moving, master, "The master");
        Expect(moving, child, "The child");

        // Not a fault of the database: the run has shown nothing about a block that moves.
        Assert.True(moved > 0, $"Seed {Seed}: everything else held, and compaction found nothing to move.");

        EngineTestInputs Inputs() => new()
        {
            Arena = new ArenaOptions { SegmentSize = Arena.MaxBlockSize, MemoryLimit = 256L * 1024 * 1024 },
            DisableBackgroundMaintenance = true,
            ObserveMaintenanceTurn = turn =>
            {
                Interlocked.Add(ref turns, turn.Admitted ? 1 : 0);
                Interlocked.Add(ref candidates, turn.CandidatesExamined);
                Interlocked.Add(ref moved, turn.SlotBytes);
            },
        };

        void ChangeBallast()
        {
            ballast.Fill();
            Thread.Sleep(20);
            ballast.Empty();
            Thread.Sleep(20);
        }

        // With a rest after some turns, in which the writers have the lock that each turn takes.
        static void Compact(EngineDatabase node)
        {
            for (var turn = 0; turn < 32; turn++)
            {
                node.TryRunMaintenanceTurn();
            }

            Thread.Sleep(1);
        }
    }

    [Fact]
    public async Task Searches_of_every_form_on_a_child_that_loads_again_and_again_beside_several_writers_answer_as_promised()
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Schema = MovingSchema.Schema, DuringEachReload = _ => Task.CompletedTask });
        var moving = new MovingEntities(nodes.Master);
        await moving.InsertAsync(() => nodes.Child.WaitForPositionAsync(nodes.Master.Position, TestWait.Bound).AsTask());
        var readers = Enumerable.Range(0, 4)
            .Select(reader => new MovingReader(moving, nodes.Child, $"Seed {Seed}, reader {reader} on the child", isMaster: false, loadsAgain: true, new Random((Seed * 100) + reader)))
            .ToList();

        for (var reload = 1; reload <= Reloads; reload++)
        {
            var loaded = false;
            var published = nodes.StepsAt(ReloadStepEnum.Published);
            var threads = ProbeThreads.RunAsync(
                output,
                () => Volatile.Read(ref loaded),
                [.. readers.Select(reader => ((Action)reader.Read, (Func<string>)(() => reader.At))), .. Writers(moving, waves: false, pause: 10)]);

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
            Expect(moving, nodes.Child, $"The child after the reload {reload}");
        }

        Report(moving, readers);
        output.WriteLine($"{nodes.StepsAt(ReloadStepEnum.Published)} reloads; {readers.Sum(reader => reader.CutOff)} searches were cut off by one.");
        Expect(moving, nodes.Master, "The master");
    }

    private static (Action Step, Func<string> At)[] Writers(MovingEntities moving, bool waves, int pause) =>
    [
        .. Enumerable.Range(1, MovingSchema.WriterCount).Select(writer =>
        {
            var random = new Random((Seed * 1_000) + writer);

            return ((Action)(() =>
            {
                moving.Write(writer, random, waves);

                if (pause > 0)
                {
                    Thread.Sleep(pause);
                }
            }), (Func<string>)(() => $"the writer {writer}"));
        }),
    ];

    private static void Expect(MovingEntities moving, EngineDatabase node, string where)
    {
        moving.ExpectEntries(node, $"{where}, seed {Seed}");
        OwnershipAudit.Expect(node);
    }

    private void Report(MovingEntities moving, List<MovingReader> readers) =>
        output.WriteLine($"Seed {Seed}: {moving.Writes} writes; {string.Join(" + ", readers.Select(reader => reader.Answers))} answers, in which {readers.Sum(reader => reader.Promised)} entities had to come.");
}
