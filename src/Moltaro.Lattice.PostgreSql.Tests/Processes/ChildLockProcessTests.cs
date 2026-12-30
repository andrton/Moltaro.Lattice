using Moltaro.Lattice.TestNode;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

public sealed class ChildLockProcessTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_second_child_process_reads_the_batch_after_the_owner_releases_or_dies(bool kill)
    {
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = DurableSchema.Compile(),
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = LoopbackAddresses.NextListenUri(),
        });
        var address = master.ListenUri!.ToString();
        await using var owner = new Node("lock-owner", store: address);
        var position = await owner.ReadAsync<string>();
        Assert.Equal(master.Position.ToString(), position);
        await using var reader = new Node("lock-reader", store: address);
        Assert.True(await reader.ReadAsync<bool>());
        Assert.Null(await master.Locks.TryAcquireSharedAsync(NodeLock.Name));

        if (kill)
        {
            await owner.KillAsync();
        }
        else
        {
            owner.CloseInput();
        }

        Assert.Equal(position, await reader.ReadAsync<string>());
        var quantities = await reader.ReadAsync<int[]>();
        Assert.Equal([21, 34], quantities);
    }
}
