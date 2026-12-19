using System.Buffers;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Engine.Tests.Replication.Handshakes;

// The name of the database in the handshake (HelloName): a child's Hello carries its name. A field of a name
// outside the rule ends the exchange before the names are compared: the codec refuses a field without the form
// of one as malformed, and the rule refuses a name it does not admit, on the child (Unavailable) and on the master
// (Refuse with Format).
public sealed class DatabaseNameHandshakeTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task The_Hello_of_a_child_carries_its_name()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);

        var handshake = await Handshake.RecordAsync(master);

        Assert.Equal(HelloName.Offset + DatabaseNames.FieldSize, handshake.Hello.Payload.Length);
        Assert.Equal(DatabaseNames.Field(TestOptions.DatabaseName), HelloName.Of(handshake.Hello));
    }

    // A relay puts the field in the HelloReply of a master of the child's name. The codec reports a malformed
    // reply as ValidationFailed, inside the Unavailable of the open.
    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData("a name of length zero", false)]
    [InlineData("a name that breaks the rule", false)]
    [InlineData("a name that starts with a digit", false)]
    [InlineData("a length of 64", true)]
    [InlineData("a byte after the name that is not zero", true)]
    public async Task A_reply_whose_name_field_the_codec_or_the_rule_refuses_ends_the_open_at_once_with_Unavailable(string field, bool malformed)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind == FrameKindEnum.HelloReply ? [HelloName.With(frame, DatabaseNames.FieldOutsideTheRule(field))] : [frame]);
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound), new EngineTestInputs());

        var failure = await Assert.ThrowsAsync<LatticeException>(() => BoundedWait.ForAsync(child.OpenAsync().AsTask(), "The open of the child"));

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(malformed, failure.InnerException is LatticeException { Error: LatticeErrorEnum.ValidationFailed });
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }

    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData("a name of length zero")]
    [InlineData("a name that breaks the rule")]
    [InlineData("a name that starts with a digit")]
    public async Task A_master_refuses_a_Hello_whose_name_breaks_the_rule_with_Format_and_leaves_nothing_registered(string field)
    {
        await using var master = await ReplicationNodes.OpenPatientMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordAsync(master);
        using var peer = await Peer.ConnectAsync(master.ListenUri!);

        await peer.SendAsync(HelloName.With(handshake.Hello, DatabaseNames.FieldOutsideTheRule(field)));
        var received = await peer.ReceiveUntilTheEndAsync();

        var refusal = Assert.Single(received);
        Assert.Equal(FrameKindEnum.Refuse, refusal.Kind);
        Assert.Equal(RefuseReasonEnum.Format, FrameCodec.ReadRefuseBody(new ReadOnlySequence<byte>(refusal.Payload)));
        await NothingRegistered.ExpectAsync(master, 100);
    }
}
