using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// The master of the tests of the turns of loading children (LatticeDatabaseOptions.ConcurrentChildLoadLimit):
// MemoryOnly, of PieceSchema, listening on loopback, with the limit, the inputs, the open timeout and the
// memory limit a test gives. Its SlowPeerTimeout lies beyond the bound, so that no load a link holds ends
// by it and a close that completes within the bound did not wait for its grace; so does its open timeout,
// unless a test gives one.
internal static class TurnMaster
{
    // The largest array a connection that waits for its turn may hold: one frame of the handshake, its
    // header, the body of a Hello and the check (Protocol). A Waiting and a Refuse are smaller.
    public const int HandshakeFrame = Protocol.HeaderSize + Protocol.HelloPayloadSize + Protocol.CheckSize;

    public static async Task<EngineDatabase> OpenAsync(int limit, EngineTestInputs? inputs = null, TimeSpan? openTimeout = null,
        long? memoryLimit = null)
    {
        var options = new LatticeDatabaseOptions
        {
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
            ConcurrentChildLoadLimit = limit,
            OpenTimeout = openTimeout ?? ReplicationNodes.BeyondTheBound,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
            MemoryLimit = memoryLimit,
        };
        var master = EngineDatabase.Create(options, inputs ?? new EngineTestInputs());

        await ListenFailure.ExplainAsync(BoundedWait.ForAsync(master.OpenAsync().AsTask(), "The open of the master"));
        return master;
    }

    // The Hello of a real child (Handshake), recorded with a child that loads and closes, once the master
    // holds nothing more for that child: no capture, no delivery and the charge it had before. A test records
    // it before it holds a turn, since the recording child needs one.
    public static async Task<Handshake> RecordHandshakeAsync(EngineDatabase master)
    {
        var charged = master.Budget.Charged;
        var handshake = await Handshake.RecordAsync(master);

        await Eventually.HoldsAsync(
            () => master.Budget.Charged == charged && master.Counters.ActiveCaptures == 0 && master.InspectHeld().DeliveryCapacityBytes == 0,
            "The master still holds memory for the child that supplied the Hello.");
        return handshake;
    }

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
}
