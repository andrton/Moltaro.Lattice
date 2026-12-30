using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// What a child refuses before it sends anything to its master: the arguments and the entity, validated in
// the order a write is validated, its arguments first and then the entity against the schema. A relay
// (FrameRelay) reads what the child sends: after its Hello only its sign of life at the end of the load and Applied
// frames, so no request reached the master.
public sealed class BeforeSendingTests
{
    [Fact]
    public async Task Entity_that_is_not_valid_is_refused_on_the_child_before_anything_is_sent()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { Time = new StillTime() });

        // Name holds a surrogate without its pair.
        var exception = await Assert.ThrowsAsync<LatticeException>(async () => await child.Set<PieceSchema.Piece>().InsertAsync(new PieceSchema.Piece { Id = 1, Name = "a\uD83Db" }).AsTask().WaitAsync(TestWait.Bound));

        Assert.Equal(LatticeErrorEnum.ValidationFailed, exception.Error);
        ExpectNothingSent(relay);
    }

    private static void ExpectNothingSent(FrameRelay relay)
    {
        var frames = relay.FromChild;

        Assert.Equal(FrameKindEnum.Hello, frames[0].Kind);
        Assert.All(frames.Skip(1), frame => Assert.True(frame.Kind is FrameKindEnum.Heartbeat or FrameKindEnum.Applied, $"The child sent a {frame.Kind}."));
    }
}
