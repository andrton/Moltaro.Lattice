using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries;

// An index over members that is declared before a unique one changes nothing in what the unique one does: a write that takes
// a value another entity holds is refused with the name of the unique index (docs/decisions/unique-indexes.md), and what it
// had prepared for the members goes with it.
public sealed class TakenValueBesideMembersTests
{
    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Item",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Codes", "Type": "List", "Element": { "Type": "Int64" } },
                { "Id": 3, "Name": "Name", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByCode", "Fields": [[2, "Element"]] }, { "Id": 2, "Name": "ByName", "Fields": [3], "Unique": true } ]
            }
          ]
        }
        """);

    public static TheoryData<string, string> Cases => new MatrixTheoryData<string, string>(["insert", "replace", "batch"], ["the master", "a child"]);

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Write_that_takes_a_value_of_a_unique_index_is_refused_by_the_name_of_that_index_and_leaves_nothing_behind(string write, string through)
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await ReplicationNodes.OpenMasterAsync(Schema, new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var node = through == "a child" ? child : master;
        var items = node.Set("Item");

        await master.Set("Item").InsertAsync(Of(master, 1, "first", [1, 2, 3]));
        await master.Set("Item").InsertAsync(Of(master, 2, "second", [3, 4, 5]));
        await child.WaitForPositionAsync(master.Position, Bound);
        EngineDatabase[] nodes = [master, child];
        var walks = nodes.Select(WalksOf).ToList();
        var headroom = master.InspectHeld().Headroom;

        // Far more members than an entity has here, some of them those it has.
        var codes = Enumerable.Range(4, 300).Select(code => (long)code);

        var refused = await Assert.ThrowsAsync<LatticeException>(() => (write switch
        {
            "insert" => items.InsertAsync(Of(node, 3, "first", codes)).AsTask(),
            "replace" => items.ReplaceAsync(Of(node, 2, "first", codes)).AsTask(),
            _ => BatchAsync(),
        }).WaitAsync(Bound));

        Assert.Equal((LatticeErrorEnum.UniqueConstraintViolation, "ByName"), (refused.Error, refused.IndexName));
        Assert.Equal(write == "batch" ? 1 : null, refused.OperationIndex);
        Assert.Equal(walks, nodes.Select(WalksOf));
        Assert.Null(node.Set("Item").Get(3L));

        await Settled.WaitAsync(master, child);
        master.DrainRetired();
        Assert.Equal(headroom, HeldInventory.ExpectAtRest(master, allocator).Headroom);

        // The first of the two takes no value, and its entries are prepared when the second is refused.
        async Task BatchAsync()
        {
            using var batch = node.CreateWriteBatch();
            batch.Replace(Of(node, 2, "second", codes));
            batch.Insert(Of(node, 3, "first", codes));
            await batch.CommitAsync();
        }
    }

    private static string WalksOf(EngineDatabase database) =>
        string.Join(" | ", new[] { "ByCode", "ByName" }.SelectMany(index => IndexContents.Of(database, "Item", index).Walk));

    private static LatticeRecord Of(ILatticeDatabase database, long id, string name, IEnumerable<long> codes) =>
        new(database.Set("Item").EntityType) { ["Id"] = id, ["Codes"] = codes.ToList(), ["Name"] = name };
}
