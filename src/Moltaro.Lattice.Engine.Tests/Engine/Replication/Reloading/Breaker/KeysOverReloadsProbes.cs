using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "a read that waits for a reload finds what the new load holds", for every kind of primary key. A load may
// hash its keys with a seed of its own, so none is given here: a hash that a read keeps from the load before finds nothing.
public sealed class KeysOverReloadsProbes
{
    private const int Entities = 30;

    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            { "Id": 1, "Name": "ByText", "Fields": [{ "Id": 1, "Name": "Key", "Type": "String" }, { "Id": 2, "Name": "Value", "Type": "Int64" }], "PrimaryKey": [1] },
            { "Id": 2, "Name": "ByTextInAnyCase", "Fields": [{ "Id": 1, "Name": "Key", "Type": "String", "Comparison": "OrdinalIgnoreCase" }, { "Id": 2, "Name": "Value", "Type": "Int64" }], "PrimaryKey": [1] },
            { "Id": 3, "Name": "ByGuid", "Fields": [{ "Id": 1, "Name": "Key", "Type": "Guid" }, { "Id": 2, "Name": "Value", "Type": "Int64" }], "PrimaryKey": [1] },
            { "Id": 4, "Name": "ByInteger", "Fields": [{ "Id": 1, "Name": "Key", "Type": "UInt64" }, { "Id": 2, "Name": "Value", "Type": "Int64" }], "PrimaryKey": [1] },
            { "Id": 5, "Name": "ByTwo", "Fields": [{ "Id": 1, "Name": "Key", "Type": "String" }, { "Id": 2, "Name": "Value", "Type": "Int64" }], "PrimaryKey": [1, 2] }
          ]
        }
        """);

    public static TheoryData<string> Types => [.. Schema.EntityTypes.Select(type => type.Name)];

    // The reads begin while the child has nothing to serve, and go on over one reload or, held until then, over two.
    [Theory]
    [MemberData(nameof(Types))]
    public async Task Reads_by_a_key_of_every_kind_that_wait_for_a_reload_find_every_entity(string type)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = Schema,
            ListenUri = MasterAndChild.Loopback,
            PendingDeliveryByteLimit = 1,
        }, new EngineTestInputs());
        await using var link = ReturningLink.Start(master.ListenUri!);
        HeldEngineCallback? held = null;

        // Starting the threads of the reads can take a busy machine longer than the default lets a read wait.
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address, reloadRead: Bound), new EngineTestInputs
        {
            AtReloadStep = step =>
            {
                if (step == ReloadStepEnum.Freed)
                {
                    Volatile.Read(ref held)!.Hold();
                }
            },
        });
        var set = child.Set(type);

        for (var reload = 1L; reload <= 2; reload++)
        {
            using var freed = new HeldEngineCallback();
            Volatile.Write(ref held, freed);
            link.Cut(refusing: true);
            await Returning.MasterServesAsync(master, 0);
            for (var entity = 0; entity < Entities; entity++)
            {
                await master.Set(type).UpsertAsync(new LatticeRecord(master.Set(type).EntityType) { ["Key"] = KeyOf(type, entity), ["Value"] = ValueOf(type, entity, reload) });
            }

            link.Refusing = false;
            await freed.ReachedAsync();
            var reads = Enumerable.Range(0, Entities).Select(entity => ReadingThread.Run(() => Read(set, type, entity, reload))).ToList();
            await Eventually.HoldsAsync(() => reads.All(ReadingThread.IsBlocked) || reads.Any(read => read.IsCompleted), "The reads do not wait for the reload.");
            Assert.DoesNotContain(reads, read => read.IsCompleted);
            freed.Release();

            var missed = (await Task.WhenAll(reads).WaitAsync(Bound)).Where(found => found.Length > 0).ToList();
            Assert.True(missed.Count == 0, $"{missed.Count} of {Entities} reads of {type} that waited for the reload {reload} did not find their entity: {string.Join("; ", missed.Take(3))}.");
        }
    }

    // What was wrong, or nothing.
    private static string Read(ILatticeSet set, string type, int entity, long reload)
    {
        var key = LookupOf(type, entity, reload);
        var value = ValueOf(type, entity, reload);
        long? found = (entity % 3) switch
        {
            0 => set.Get(key)?.Get<long>("Value"),
            1 => set.TryGet(key, out var record, out _) ? record.Get<long>("Value") : null,
            _ => set.TryView(key, static view => view["Value"].Get<long>(), out var viewed) ? viewed : null,
        };
        return found == value ? "" : $"{key} gave {found?.ToString() ?? "nothing"}, not {value}";
    }

    private static object LookupOf(string type, int entity, long reload) =>
        type == "ByTwo" ? PrimaryKey.Create($"key {entity}", ValueOf(type, entity, reload)) : KeyOf(type, entity);

    private static object KeyOf(string type, int entity) => type switch
    {
        "ByGuid" => new Guid(entity, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
        "ByInteger" => (ulong)entity,
        _ => $"key {entity}",
    };

    // The value of the composite key is a part of it, so it stays.
    private static long ValueOf(string type, int entity, long reload) => type == "ByTwo" ? entity : (reload * 1_000) + entity;
}
