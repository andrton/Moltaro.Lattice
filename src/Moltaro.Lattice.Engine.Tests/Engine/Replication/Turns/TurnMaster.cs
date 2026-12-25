using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// The master of the tests of the turns of loading children (LatticeDatabaseOptions.ConcurrentChildLoadLimit):
// MemoryOnly, of PieceSchema, listening on loopback, with the limit, the inputs, the open timeout, the
// memory limit and the address a test gives. Its SlowPeerTimeout lies beyond the bound, so that no load a
// link holds ends by it and a close that completes within the bound did not wait for its grace; so does its
// open timeout, unless a test gives one.
internal static class TurnMaster
{
    // The largest array a connection that waits for its turn may hold: one frame of the handshake, its
    // header, the body of a Hello and the check (Protocol). A Waiting and a Refuse are smaller.
    public const int HandshakeFrame = Protocol.HeaderSize + Protocol.HelloPayloadSize + Protocol.CheckSize;

    public static Task<EngineDatabase> OpenAsync(int limit, EngineTestInputs? inputs = null, TimeSpan? openTimeout = null,
        long? memoryLimit = null, Uri? listenUri = null) =>
        ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = listenUri ?? MasterAndChild.Loopback,
            ConcurrentChildLoadLimit = limit,
            OpenTimeout = openTimeout ?? ReplicationNodes.BeyondTheBound,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
            MemoryLimit = memoryLimit,
        }, inputs ?? new EngineTestInputs());

    // Waits until the master counts the connections given as waiting for a turn.
    public static Task WaitingAsync(EngineDatabase master, int count) =>
        Eventually.HoldsAsync(() => master.LoadTurns!.Waiting == count, $"The master does not count {count} connections waiting for a turn.");

    // The cursors of the delivery tail: one for each connection whose capture is registered.
    public static int Cursors(EngineDatabase master)
    {
        var delivery = master.Parts!.Delivery;
        lock (delivery.Writes)
        {
            return delivery.CursorCount;
        }
    }

    // The cursors among them whose connection was lost: the claims of children that may come back.
    public static int Claims(EngineDatabase master)
    {
        var delivery = master.Parts!.Delivery;
        lock (delivery.Writes)
        {
            return delivery.ClaimCount;
        }
    }
}
