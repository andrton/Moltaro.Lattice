using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// A child with little memory. Its master holds the first round of small entries, keeps next to nothing for it and gives it
// up for that alone, however long it stands still: a full child stays as it is until the test goes on. A child that waits for
// memory does not read, so its next sign of life, which the PeerSilenceTimeout of its master sets, tells it that it is lost.
internal sealed class OutgrownNodes : ReturningNodes
{
    public static Task<OutgrownNodes> OpenAsync(ArenaOptions memory) => OpenAsync(new OutgrownNodes(), async nodes =>
    {
        nodes.Master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = ReloadSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            PendingDeliveryByteLimit = 64 * 1024,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
            PeerSilenceTimeout = TimeSpan.FromSeconds(3),
        }, new EngineTestInputs());
        await ReloadSchema.WriteRoundAsync(nodes.Master, 1);
        nodes.Link = ReturningLink.Start(nodes.Master.ListenUri!);
        nodes.Child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(nodes.Link.Address), new EngineTestInputs { Arena = memory });
    });
}
