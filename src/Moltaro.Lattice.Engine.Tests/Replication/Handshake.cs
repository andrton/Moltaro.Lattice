using System.Buffers;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Replication;

// The handshake of a real child with a real master, read from a relay between them (FrameRelay): the
// Hello the child sent, which is the Hello of a child that holds nothing yet — an empty database
// identity, history zero and an empty schema fingerprint — with the formats and the case table version
// of this process; and the HelloReply of the master, which names its database, its history and the
// fingerprint of its schema. A test that sends a Hello of its own starts from the child's, and takes
// the identity of the master from its reply where a value has to be the master's. The child loads, and
// the master has seen it close before Record returns.
internal sealed class Handshake
{
    private readonly WireFrame _hello;

    private Handshake(WireFrame hello, HelloBody child, HelloBody master)
    {
        _hello = hello;
        Child = child;
        Master = master;
    }

    // The frame of the child's Hello, as another child like it sends it: each one read names an instance of its own, since a
    // master ends the older connections of the same instance.
    public WireFrame Hello => HelloWith(Child with { Instance = Guid.NewGuid() });

    public HelloBody Child { get; }

    public HelloBody Master { get; }

    public static async Task<Handshake> RecordAsync(EngineDatabase master)
    {
        await using var relay = FrameRelay.Start(master.ListenUri!);

        await using (await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { Time = new StillTime() }))
        {
        }

        await relay.ClosedAsync();

        var hello = relay.FromChild[0];
        var reply = relay.FromMaster[0];

        Assert.Equal(FrameKindEnum.Hello, hello.Kind);
        Assert.Equal(FrameKindEnum.HelloReply, reply.Kind);

        return new Handshake(hello, HelloOf(hello), HelloOf(reply));
    }

    // Records the handshake, then waits until the master holds nothing more for the child that supplied it:
    // no capture, and the charge and the delivery capacity it had before, since the tail keeps a block for a
    // child still connected. A child of the test that needs a turn to load records first, before the test
    // holds one.
    public static async Task<Handshake> RecordSettledAsync(EngineDatabase master)
    {
        var charged = master.Budget.Charged;
        var delivery = master.InspectHeld().DeliveryCapacityBytes;
        var handshake = await RecordAsync(master);

        await Eventually.HoldsAsync(
            () => master.Budget.Charged == charged && master.Counters.ActiveCaptures == 0 && master.InspectHeld().DeliveryCapacityBytes == delivery,
            "The master still holds memory for the child that supplied the Hello.");
        return handshake;
    }

    // The frame of the child's Hello with the body given in its place.
    public WireFrame HelloWith(in HelloBody body)
    {
        var output = new ArrayBufferWriter<byte>();

        FrameCodec.WriteHelloBody(output, in body);
        return _hello.WithPayload(output.WrittenSpan);
    }

    private static HelloBody HelloOf(WireFrame frame) => FrameCodec.ReadHelloBody(new ReadOnlySequence<byte>(frame.Payload));
}
