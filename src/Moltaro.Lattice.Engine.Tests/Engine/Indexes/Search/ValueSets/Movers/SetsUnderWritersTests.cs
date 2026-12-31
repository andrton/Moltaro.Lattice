using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// Searches by a set and with conditions in every form, on a master and on its child, while one writer moves entities between
// the values of the set and of the conditions and out of them, and exchanges unique slots by batches. No entity comes twice,
// each as some write left it, no older than what the node had promised before the step that returned it began, and those
// that never move come every time.
// LATTICE_SET_WRITES gives the writes of a long run.
public sealed class SetsUnderWritersTests(ITestOutputHelper output)
{
    private static readonly int Writes = LongRun.Number("LATTICE_SET_WRITES", 3_000);

    [Fact]
    public Task Searches_beside_a_writer_that_moves_entities_between_the_values_of_the_set_return_each_once_and_nothing_stale() =>
        RunAsync(MovementReader.BySets);

    [Fact]
    public Task Searches_with_conditions_beside_a_writer_that_moves_entities_between_their_values_return_each_once_and_only_in_a_state_that_matches() =>
        RunAsync(MovementReader.WithConditions);

    private async Task RunAsync(IReadOnlyList<MoverSearch> searched)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(MoverSchema.Schema);
        var movement = new Movement(master);
        await movement.InsertAsync();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

        // Every third reader reads the child. The readers of a node share their keys and conditions.
        var onMaster = MadeOn(master);
        var onChild = MadeOn(child);
        var readers = Enumerable.Range(0, 6)
            .Select(reader => new MovementReader(movement, reader % 3 == 2 ? child : master, isChild: reader % 3 == 2, reader, reader % 3 == 2 ? onChild : onMaster)).ToArray();

        await ReadersAndWriter.RunAsync(readers.Length, reader => readers[reader].Read, () => OwnThread.Run(() => movement.Write(Writes)));

        output.WriteLine($"{Writes} writes, {string.Join(" + ", readers.Select(reader => reader.Searches))} searches, {readers.Sum(reader => reader.Moved)} entities that move came.");
        Assert.True(readers.Sum(reader => reader.Moved) > 0, "No entity that moves came.");

        (MoverSearch, IndexKey, LatticeIndexCondition<Mover>[])[] MadeOn(EngineDatabase node) => [.. searched.Select(search => (search, search.Key(), search.ConditionsOn(node)))];
    }
}
