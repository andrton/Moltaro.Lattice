using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A single delete a child forwards is never refused for the memory of the master, as a single delete made on
// the master is not: refused in its resolution, it takes the reserve the master keeps for one delete, and a
// second delete waits while the first holds it (docs/decisions/write-admission.md, Q70 and Q89). The master
// holds a charged array that leaves no room (LeaveAbout), once the queue of what is retired has its places and
// nothing is retired. Scalar has an Int64 key, Composite a key of a String and an Int64.
public sealed class ForwardedDeleteTests
{
    private static readonly LatticeSchema Keys = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Scalar",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Body", "Type": "String" } ],
              "PrimaryKey": [1]
            },
            {
              "Id": 2, "Name": "Composite",
              "Fields": [
                { "Id": 1, "Name": "Region", "Type": "String" },
                { "Id": 2, "Name": "Number", "Type": "Int64" },
                { "Id": 3, "Name": "Body", "Type": "String" }
              ],
              "PrimaryKey": [1, 2]
            }
          ]
        }
        """);

    [Theory]
    [InlineData("Scalar")]
    [InlineData("Composite")]
    public async Task A_forwarded_single_delete_at_a_full_master_budget_commits_for_a_present_key_and_reports_an_absent_key_absent(string entityType)
    {
        await using var nodes = await ForwardingNodes.OpenAsync(Keys);
        await StoreAsync(nodes, entityType, 1, 2);
        var records = nodes.Child.Set(entityType);

        using (LeaveAbout(nodes.Master, 0, out _))
        {
            var absent = await DeleteAsync(records, 3).WaitAsync(Bound);
            var present = await DeleteAsync(records, 2).WaitAsync(Bound);

            Assert.False(absent.Changed);
            Assert.True(present.Changed);
            Assert.Equal(present.Position, nodes.Master.Position);
        }

        Assert.Null(Get(nodes.Master.Set(entityType), 2));
        Assert.Null(Get(records, 2));
        Assert.NotNull(Get(records, 1));
        await nodes.ExpectTheChildKeptItsMasterAsync(child => child.Set(entityType).InsertAsync(RecordOf(child.Set(entityType), 4, "after")).AsTask());
        Assert.NotNull(Get(nodes.Master.Set(entityType), 4));
    }

    // A read held inside the protection (HeldRead) keeps what the first delete freed retired, so the reserve it
    // took is not whole again until the read leaves.
    [Fact]
    public async Task A_second_forwarded_delete_waits_while_the_first_holds_the_reserve_and_commits_once_the_reserve_is_whole_again()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(Keys);
        await StoreAsync(nodes, "Scalar", 1, 2);
        var records = nodes.Child.Set("Scalar");
        using var full = LeaveAbout(nodes.Master, 0, out _);
        using var read = await HeldRead.StartAsync(nodes.Master, () => nodes.Master.Set("Scalar").Get(1L)?.Get<long>("Id"));

        Assert.True((await records.DeleteAsync(1L).AsTask().WaitAsync(Bound)).Changed);
        Assert.True(nodes.Master.Counters.Arena.RetiredBytes > 0, "What the first delete freed was released while a read held it.");

        var waits = RefusedWriteWait.Begins(nodes.Master);
        var second = records.DeleteAsync(2L).AsTask();
        await RefusedWriteWait.ExpectWaitingAsync(waits, second);

        Assert.Contains(await read.ReleaseAsync(), new long?[] { 1L, null });
        Assert.True((await second.WaitAsync(Bound)).Changed);
        Assert.Null(nodes.Master.Set("Scalar").Get(2L));
        Assert.Null(records.Get(2L));
    }

    // Stores a record of each number and replaces the first once, so that the queue of what is retired has its
    // places, then releases what was retired; the child applies all of it.
    private static async Task StoreAsync(ForwardingNodes nodes, string entityType, params long[] numbers)
    {
        var records = nodes.Master.Set(entityType);
        foreach (var number in numbers)
        {
            await records.InsertAsync(RecordOf(records, number, "stored")).AsTask().WaitAsync(Bound);
        }

        var replaced = await records.ReplaceAsync(RecordOf(records, numbers[0], "replaced")).AsTask().WaitAsync(Bound);
        nodes.Master.DrainRetired();
        await nodes.Child.WaitForPositionAsync(replaced.Position, Bound);
    }

    // A Scalar is deleted and read by its Int64 key, a Composite by the key of "north" and the number.
    private static Task<LatticeWriteResult> DeleteAsync(ILatticeSet records, long number) =>
        IsScalar(records)
            ? records.DeleteAsync(number).AsTask()
            : records.DeleteAsync(PrimaryKey.Create("north", number)).AsTask();

    private static LatticeRecord? Get(ILatticeSet records, long number) =>
        IsScalar(records) ? records.Get(number) : records.Get(PrimaryKey.Create("north", number));

    private static bool IsScalar(ILatticeSet records) => records.EntityType.Name == "Scalar";

    private static LatticeRecord RecordOf(ILatticeSet records, long number, string body) =>
        IsScalar(records)
            ? new LatticeRecord(records.EntityType) { ["Id"] = number, ["Body"] = body }
            : new LatticeRecord(records.EntityType) { ["Region"] = "north", ["Number"] = number, ["Body"] = body };
}
