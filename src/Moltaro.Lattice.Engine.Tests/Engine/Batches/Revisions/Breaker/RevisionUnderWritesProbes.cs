using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Versions;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Batches.Revisions.Breaker;

// Probe against "a read never pairs the content of one state with the revision of another"
// (docs/design/arena-protocol.md, "The stamp of a root entry"), under a leadership whose random half fills the member
// mark, on the master and on a child that applies the same writes. Each write gives its entities a name of its own, and
// the versions it writes back say afterwards which revision every name had. A wrong order of two adjacent stores shows
// here only by luck: MemberRevisionUnderReadsTests is the load for that.
public sealed class RevisionUnderWritesProbes
{
    private const int Entities = 4;

    private const int Writes = 6_000;

    private const int ReadersOfEachNode = 2;

    [Fact]
    public async Task Every_read_beside_batches_single_writes_and_deletes_returns_the_revision_of_the_state_it_copied_on_the_master_and_on_a_child()
    {
        await using var master = await OpenMasterAsync(new ControlledProvider(), nonce: 0x8000_0001, VersionedTypes.Schema);
        await using var child = await OpenChildAsync(master);
        var given = new Dictionary<(long Id, string Name), string>();
        var read = new ConcurrentDictionary<(long Id, string Name, string Revision), bool>();
        await WriteAsync(master, 0, given);

        await ReadersAndWriter.RunAsync(
            2 * ReadersOfEachNode,
            reader =>
            {
                var set = (reader < ReadersOfEachNode ? master : child).Set(VersionedTypes.Stamped);
                var random = new Random(reader);

                return () => Read(set, random.NextInt64(1, Entities + 1), read);
            },
            async () =>
            {
                for (var write = 1; write <= Writes; write++)
                {
                    await WriteAsync(master, write, given);
                }

                await child.WaitForPositionAsync(master.Position);
            });

        Assert.All(read.Keys, state => Assert.Equal(given[(state.Id, state.Name)], state.Revision));
        Assert.True(read.Count > Entities * 10, $"The readers met only {read.Count} states of {given.Count}.");
    }

    // By key as a record and as a view, and among all entities.
    private static void Read(ILatticeSet set, long id, ConcurrentDictionary<(long, string, string), bool> read)
    {
        if (set.TryGet(id, out var record, out var revision))
        {
            Assert.Equal(revision.ToString(), record["Version"]);
            read.TryAdd((id, (string)record["Name"]!, revision.ToString()), true);
        }

        if (set.TryView(id, static view => view["Name"].GetString() + " " + view.Revision, out var viewed))
        {
            var end = viewed.LastIndexOf(' ');
            read.TryAdd((id, viewed[..end], viewed[(end + 1)..]), true);
        }

        foreach (var entity in set.Enumerate())
        {
            read.TryAdd(((long)entity["Id"]!, (string)entity["Name"]!, (string)entity["Version"]!), true);
        }
    }

    // In turn: a batch that writes every entity, each at another place than in the batch before; a single write; and a batch
    // that deletes one entity, which the next batch inserts again into a freed entry.
    private static async Task WriteAsync(EngineDatabase master, int write, Dictionary<(long, string), string> given)
    {
        var records = Enumerable.Range(0, Entities)
            .Select(place => VersionedTypes.Of(master, VersionedTypes.Stamped, 1 + ((place + write) % Entities), $"write {write}")).ToArray();
        switch (write % 3)
        {
            case 0:
                await UpsertAsync(master, records, deleted: null);
                break;
            case 1:
                records = records[..1];
                await master.Set(VersionedTypes.Stamped).UpsertAsync(records[0]);
                break;
            default:
                var deleted = (long)records[0]["Id"]!;
                records = records[1..];
                await UpsertAsync(master, records, deleted);
                break;
        }

        foreach (var record in records)
        {
            given.Add(((long)record["Id"]!, (string)record["Name"]!), (string)record["Version"]!);
        }
    }

    private static async Task UpsertAsync(EngineDatabase master, LatticeRecord[] records, long? deleted)
    {
        using var batch = master.CreateWriteBatch();
        if (deleted is { } id)
        {
            batch.Delete(VersionedTypes.Stamped, id);
        }

        foreach (var record in records)
        {
            batch.Upsert(record);
        }

        await batch.CommitAsync();
    }
}
