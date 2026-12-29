using System.Buffers.Binary;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// What children acknowledged to their master.
internal static class Acknowledged
{
    // The sequences, in the order the child sent them through the relay.
    public static ulong[] By(FrameRelay relay) =>
        [.. relay.FromChild.Where(frame => frame.Kind == FrameKindEnum.Applied)
            .Select(frame => BinaryPrimitives.ReadUInt64LittleEndian(frame.Payload))];

    // The master has taken in the first Applied of every load. Until then neither the age of a change nor the time of a
    // send after LoadEnd counts against the child: a test that moves the master's clock of delivery waits for this first.
    public static Task FirstAsync(EngineDatabase master) =>
        Eventually.HoldsAsync(() => !ConnectionProbe.AnyLoads(master), "The master did not take in the first Applied of a load.");
}
