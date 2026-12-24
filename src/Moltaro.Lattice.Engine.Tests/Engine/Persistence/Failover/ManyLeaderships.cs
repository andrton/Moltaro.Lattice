using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;

// A store led by more masters than its line holds, each of which wrote. The first inserted the entities 1 and saved the
// base; the second inserted the entities 2, which the journal alone holds, while a child was connected. Nothing changed
// them since. Every master is opened, since what is tested is that each one keeps what it finds.
public sealed class ManyLeaderships : IAsyncLifetime
{
    private readonly ControlledProvider _store = new();

    // The states of the entities as their masters read them, and those of the entities 2 as the child received them from
    // the stream.
    internal KeptState[] InTheBase { get; private set; } = [];
    internal KeptState[] InTheJournal { get; private set; } = [];
    internal KeptState[] FromTheStream { get; private set; } = [];

    public async ValueTask InitializeAsync()
    {
        await using (var first = await OpenMasterAsync(_store, schema: VersionedTypes.Schema))
        {
            await InsertAsync(first, 1);
            InTheBase = Read(first, 1);
            await first.CheckpointAsync();
        }

        await using (var second = await OpenMasterAsync(_store, schema: VersionedTypes.Schema))
        {
            await using var child = await OpenChildAsync(second);
            var inserted = await InsertAsync(second, 2);
            InTheJournal = Read(second, 2);
            await child.WaitForPositionAsync(inserted);
            FromTheStream = Read(child, 2);
        }

        var numbers = _store.Head.Leaderships.ToArray();
        for (var id = 3; id < LongestLine + 3; id++)
        {
            await using var master = await _store.OpenJournalOnlyAsync(VersionedTypes.Schema);
            await master.Set(VersionedTypes.Numbered).InsertAsync(VersionedTypes.Of(master, VersionedTypes.Numbered, id, "later"));
        }

        Assert.Equal(LongestLine, _store.Head.Leaderships.Length);
        Assert.Empty(_store.Head.Leaderships.ToArray().Intersect(numbers));
        Assert.Equal(1ul, _store.Head.BaseSequence);
    }

    // The next master, on a store of its own.
    internal Task<EngineDatabase> OpenNextAsync() => OpenMasterAsync(_store.Copy(), schema: VersionedTypes.Schema);

    // The states of the entity of each type with the number.
    internal static KeptState[] Read(EngineDatabase node, long id) =>
        [VersionedTypes.Read(node, VersionedTypes.Numbered, id), VersionedTypes.Read(node, VersionedTypes.Stamped, id)];

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<LatticePosition> InsertAsync(EngineDatabase master, long id)
    {
        using var batch = master.CreateWriteBatch();
        batch.Insert(VersionedTypes.Of(master, VersionedTypes.Numbered, id, "unchanged"));
        batch.Insert(VersionedTypes.Of(master, VersionedTypes.Stamped, id, "unchanged"));

        return (await batch.CommitAsync()).Position;
    }
}
