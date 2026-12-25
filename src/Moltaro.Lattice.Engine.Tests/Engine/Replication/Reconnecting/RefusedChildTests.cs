using System.Buffers;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A child that was ready and now finds a master that answers and will not have it. An earlier attempt would not help, so
// it pauses for the longest time from the first answer on, says why, and comes back by itself once the master accepts it.
// An open that meets the same master fails at once: Opening.DatabaseNameTests, Replication.Handshakes.RefusedPeerTests.
public sealed class RefusedChildTests
{
    private const int Shortest = 100;

    private const int Longest = 5_000;

    // name: a master of another database name. history: one that was opened again and holds another database. The other
    // three are answers of a master of another version, or of a node that is no master, made by the link.
    [Theory]
    [InlineData("name", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("refused format", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("refused role", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("replied format", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("history", LatticeStatusReasonEnum.ReloadRequired)]
    public async Task A_ready_child_that_its_master_does_not_accept_says_why_asks_after_the_longest_pause_and_comes_back_once_it_is_accepted(
        string difference, LatticeStatusReasonEnum reason)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var stranger = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = difference == "name" ? "another" : TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
        }, new EngineTestInputs());
        if (difference is "name" or "history")
        {
            nodes.Link.LeadTo(stranger.ListenUri!);
        }

        var mended = false;
        nodes.Link.FromMaster = (pass, frame) => ValueTask.FromResult<WireFrame?>(
            pass.Number > 1 && frame.Kind == FrameKindEnum.HelloReply && !Volatile.Read(ref mended) ? AnswerOf(difference, frame) : frame);
        nodes.Link.Cut();

        for (var answer = 1; answer <= 3; answer++)
        {
            await nodes.Link.PassAsync(1 + answer);
            await nodes.PauseArmedAsync(Longest);
            var missed = await InsertAsync(nodes.Master, 1 + answer);
            var waiting = nodes.Child.WaitForPositionAsync(missed.Position, ReplicationNodes.BeyondTheBound).AsTask();
            await ExpectAwayAsync(nodes.Child, reason, held: 1, waiting);
            if (answer == 3)
            {
                Volatile.Write(ref mended, true);
                nodes.Link.LeadTo(nodes.Master.ListenUri!);
            }

            await nodes.PassPauseAsync(Longest);
        }

        await ResumedAsync(nodes.Child, nodes.Link, pass: 5);
        await Eventually.AtAsync(nodes.Child, nodes.Master.Position);
    }

    private static WireFrame AnswerOf(string difference, WireFrame reply)
    {
        if (difference is "name" or "history")
        {
            return reply;
        }

        var body = new ArrayBufferWriter<byte>();
        if (difference == "replied format")
        {
            var master = FrameCodec.ReadHelloBody(new ReadOnlySequence<byte>(reply.Payload));
            FrameCodec.WriteHelloBody(body, master with { WireFormat = master.WireFormat + 1 });
            return reply.WithPayload(body.WrittenSpan);
        }

        FrameCodec.WriteRefuseBody(body, difference == "refused role" ? RefuseReasonEnum.Role : RefuseReasonEnum.Format);
        return reply.WithKind((ushort)FrameKindEnum.Refuse).WithPayload(body.WrittenSpan);
    }
}
