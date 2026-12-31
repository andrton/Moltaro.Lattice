using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.NumberedNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A read by the full key of a unique index finds the owner the last write gave a value, and none for a value no entity has
// any more, on a master that recovered from its journal and on a child that came back to its master.
public sealed class OwnerAfterARecoveryTests
{
    // The owner of each number of Numbered before the changes, and after them; null for a number nobody has.
    private static readonly Dictionary<long, long?> Before = new() { [10] = 1, [20] = 2, [30] = 3, [40] = 4, [45] = null };

    private static readonly Dictionary<long, long?> After = new() { [10] = 2, [20] = 1, [30] = 5, [40] = null, [45] = 4 };

    [Fact]
    public async Task Master_that_recovered_finds_the_owners_the_last_write_left()
    {
        var provider = new ControlledProvider();

        await using (var master = await provider.OpenJournalOnlyAsync(UniqueSchema.Schema))
        {
            await InsertAsync(master);
            await ChangeAsync(master);
        }

        await using var recovered = await provider.OpenJournalOnlyAsync(null);

        Assert.True(provider.JournalEntriesRead > 0);
        Expect(recovered, After);
    }

    [Fact]
    public async Task Child_that_came_back_finds_the_owners_of_the_position_it_is_at()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(UniqueSchema.Schema);
        await InsertAsync(master);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await Returning.OpenChildAsync(link);
        Expect(child, Before);

        link.Cut(refusing: true);
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        await ChangeAsync(master);

        // Without its master the child stays where it was.
        Expect(child, Before);

        link.Refusing = false;
        await Returning.ResumedAsync(child, link);
        await child.WaitForPositionAsync(master.Position, Bound);

        Expect(child, After);
    }

    private static async Task InsertAsync(EngineDatabase master)
    {
        for (var id = 1L; id <= 4; id++)
        {
            await master.Set<UniqueSchema.Numbered>().InsertAsync(Of(id, 10 * id));
        }
    }

    // Two entities exchange their numbers, one is deleted and another inserted with its number, and one takes a new number.
    private static async Task ChangeAsync(EngineDatabase master)
    {
        using var batch = master.CreateWriteBatch();
        batch.Replace(Of(1, 20));
        batch.Replace(Of(2, 10));
        batch.Delete<UniqueSchema.Numbered, long>(3L);
        batch.Insert(Of(5, 30));
        batch.Replace(Of(4, 45));
        await batch.CommitAsync();
    }

    private static void Expect(EngineDatabase node, Dictionary<long, long?> owners)
    {
        foreach (var form in OwnerRead.Forms)
        {
            Assert.Equal(owners, owners.Keys.ToDictionary(number => number, number => OwnerRead.Of(node, form, number)));
        }
    }
}
