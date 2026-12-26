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

    // name: a master of another database name. history: one that was opened again and holds another database. The others are
    // answers of a master of another version or schema, or of a node that is no master, made by the link.
    [Theory]
    [InlineData("name", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("refused format", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("refused role", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("replied format", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("history", LatticeStatusReasonEnum.ReloadRequired)]
    [InlineData("refused schema", LatticeStatusReasonEnum.ReloadRequired)]
    public async Task A_ready_child_that_its_master_does_not_accept_says_why_asks_after_the_longest_pause_and_comes_back_once_it_is_accepted(
        string difference, LatticeStatusReasonEnum reason)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var stranger = await OpenStrangerAsync(difference);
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

        // Only a connection that stands for the longest pause begins the steps again, after a refusal too.
        await nodes.LoseAsync(nextPause: Longest);
    }

    // Nobody is there to say that the reason has gone.
    [Theory]
    [InlineData("name", LatticeStatusReasonEnum.MasterRefused)]
    [InlineData("history", LatticeStatusReasonEnum.ReloadRequired)]
    public async Task The_reason_of_a_refusal_stays_while_the_next_attempts_reach_nobody(string difference, LatticeStatusReasonEnum reason)
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        await using var stranger = await OpenStrangerAsync(difference);
        nodes.Link.LeadTo(stranger.ListenUri!);
        nodes.Link.Cut();
        await nodes.PauseArmedAsync(Longest);
        await AwayAsync(nodes.Child, reason);

        nodes.Link.Refusing = true;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await nodes.PassPauseAsync(Longest);
            await nodes.PauseArmedAsync(Longest);
            await AwayAsync(nodes.Child, reason);
        }
    }

    // A master of another version of the protocol cannot read the Hello and ends the connection without an answer
    // (Silence.HeartbeatHandshakeTests), which the child cannot tell from a network that fails.
    [Fact]
    public async Task A_child_whose_master_speaks_another_version_of_the_protocol_says_ConnectionLost_and_goes_on_trying()
    {
        await using var nodes = await PausedNodes.OpenAsync(Shortest, Longest);
        var mended = false;
        nodes.Link.FromChild = (pass, frame) => ValueTask.FromResult<WireFrame?>(
            pass.Number > 1 && !Volatile.Read(ref mended) ? frame.WithProtocolVersion((ushort)(frame.ProtocolVersion + 1)) : frame);
        nodes.Link.Cut();

        foreach (var pause in new[] { Shortest, 2 * Shortest, 4 * Shortest })
        {
            await nodes.PauseArmedAsync(pause);
            await AwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost);
            Volatile.Write(ref mended, pause == 4 * Shortest);
            await nodes.PassPauseAsync(pause);
        }

        await ResumedAsync(nodes.Child, nodes.Link, pass: 5);
    }

    private static Task<EngineDatabase> OpenStrangerAsync(string difference) =>
        ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = difference == "name" ? "another" : TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
        }, new EngineTestInputs());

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

        FrameCodec.WriteRefuseBody(body, difference switch
        {
            "refused role" => RefuseReasonEnum.Role,
            "refused schema" => RefuseReasonEnum.Schema,
            _ => RefuseReasonEnum.Format,
        });
        return reply.WithKind((ushort)FrameKindEnum.Refuse).WithPayload(body.WrittenSpan);
    }
}
