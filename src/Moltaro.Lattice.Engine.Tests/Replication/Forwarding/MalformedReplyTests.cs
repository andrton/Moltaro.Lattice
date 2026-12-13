using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding;

// What a child receives in a reply is checked before it is used
// (docs/decisions/replication-and-hosting.md, "Trust between the nodes of one database"):
// ForwardEncoding.ReadReply refuses a body that is truncated or malformed with ValidationFailed, and the
// correlation id pairs a reply with its request, while 0 stays the load and the stream. A reply that is
// not valid is a frame of the master that is not valid, so the child ends its connection, as it does for a
// frame or a transaction that is not valid, and keeps serving its reads, Ready; its writes end as at any
// end of a connection without Closed: a write whose last frame the connection had not taken is not
// executed and ends in Unavailable, and a write it had sent whole and whose reply it did not take ends in
// IndeterminateOutcome. A relay (FrameRelay) changes the reply of the master on its way: another
// correlation id, the id 0, a body one byte short, a refusal for a unique index that the entity type of
// the write does not declare, UniqueConstraintViolation without its index, and another refusal with one;
// or it passes a reply twice, after which the second is the reply of a request already answered. The relay
// numbers the frames it passes again where it adds one.
public sealed class MalformedReplyTests
{
    public static IEnumerable<TheoryDataRow<string>> Damages =>
    [
        new("an unknown correlation id"),
        new("the correlation id 0"),
        new("a body one byte short"),
        new("a refusal for a unique index the entity type does not declare"),
        new("a refusal for a unique index without the index"),
        new("another refusal with a unique index"),
    ];

    [Theory]
    [MemberData(nameof(Damages))]
    public async Task Child_that_receives_a_reply_that_is_not_valid_ends_its_connection_and_the_write_ends_in_IndeterminateOutcome(string damage)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => frame.Kind == ForwardPayload.WriteReply ? [Damaged(frame, damage)] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);

        var exception = await Assert.ThrowsAsync<LatticeException>(async () => await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)));
        await relay.ChildEndedAsync();

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, exception.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
    }

    [Fact]
    public async Task A_first_reply_fragment_during_catch_up_fails_the_open_with_Unavailable()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var write = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.LoadEnd)
            {
                return [frame];
            }

            // The child has sent no requests. If it accepts even this first fragment, the
            // following transaction lets it reach Ready without ever seeing the rest of the reply.
            var end = LoadEndPayload.Of(frame);
            var first = ForwardPayload.Frames(ForwardPayload.WriteReply, 1, frame.StreamSequence + 1,
                ForwardPayload.Result(write.Position, changed: true), framePayload: sizeof(ulong) + 1)[0];
            var transaction = WireFrame.Make(FrameKindEnum.Transaction, Protocol.EndsABody, 0, frame.StreamSequence + 2,
                TransactionPayload.Make(end.End, count: 1, [TransactionPayload.Unchanged]));
            return [frame.WithPayload((end with { Start = end.End - 1 }).ToBytes()), first, transaction];
        });
        await using var child = LatticeDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound));

        var error = await Assert.ThrowsAsync<LatticeException>(() => child.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        Assert.Contains(relay.ToChild, frame => frame.Kind == ForwardPayload.WriteReply && !frame.EndsABody);
        Assert.DoesNotContain(relay.FromChild, frame => frame.Kind == FrameKindEnum.Applied);
    }

    [Fact]
    public async Task A_reply_announcing_more_bytes_than_a_sequence_can_hold_ends_following_before_its_transaction()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != ForwardPayload.WriteReply)
            {
                return [frame];
            }

            var first = ForwardPayload.Frames(frame.Kind, frame.CorrelationId, frame.StreamSequence,
                ForwardPayload.BodyOf([frame]), announcedLength: (ulong)long.MaxValue + 1, framePayload: sizeof(ulong));
            return [first[0]];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
        var initial = child.Position;
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();

        await relay.ChildEndedAsync();
        var error = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error.Error);
        Assert.Equal(initial, child.Position);
    }

    [Fact]
    public async Task Child_that_receives_a_reply_to_a_request_already_answered_ends_its_connection()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 1, dataBytes: 16);
        var added = 0UL;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            var passed = frame.WithStreamSequence(frame.StreamSequence + added);

            if (frame.Kind != ForwardPayload.WriteReply || added > 0)
            {
                return [passed];
            }

            added = 1;
            return [passed, passed.WithStreamSequence(passed.StreamSequence + 1)];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);

        // The insert of a key the master holds is refused, and its reply is the end of the write.
        var exception = await Assert.ThrowsAsync<LatticeException>(async () => await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)));
        await relay.ChildEndedAsync();

        Assert.Equal(LatticeErrorEnum.DuplicateKey, exception.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
    }

    public static IEnumerable<TheoryDataRow<string>> PositionsNotAhead =>
    [
        new("the position the child has applied"),
        new("a position before it"),
    ];

    // The reply of a forwarded write reaches the child before the transaction of that write
    // (docs/design/milestone-1-engine-contract.md, the forwarding of a write), so a success names a
    // position above the one the child has applied when the reply arrives. One that does not is a reply
    // that is not valid, and the child ends its connection as for the replies above. The master holds two
    // pieces, so the child is at the position 2 after its load; the relay gives the success the position
    // the row names.
    [Theory]
    [MemberData(nameof(PositionsNotAhead))]
    public async Task Child_that_receives_a_success_whose_position_is_not_above_what_it_has_applied_ends_its_connection_and_the_write_ends_in_IndeterminateOutcome(string position)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var applied = master.Position;
        var replied = position == "a position before it"
            ? ForwardPayload.PositionOf(ForwardPayload.HistoryOf(applied), PositionSequence.Of(applied) - 1)
            : applied;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind == ForwardPayload.WriteReply
                ? ForwardPayload.Frames(ForwardPayload.WriteReply, frame.CorrelationId, frame.StreamSequence, ForwardPayload.Result(replied, changed: true))
                : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);

        Assert.Equal(applied, child.Position);

        var exception = await Assert.ThrowsAsync<LatticeException>(async () => await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8)));
        await relay.ChildEndedAsync();

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, exception.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        Assert.Equal(applied, child.Position);
    }

    private static WireFrame Damaged(WireFrame reply, string damage)
    {
        switch (damage)
        {
            case "an unknown correlation id":
                return reply.WithCorrelationId(reply.CorrelationId + 1_000);

            case "the correlation id 0":
                return reply.WithCorrelationId(0);

            case "a body one byte short":
                var body = ForwardPayload.BodyOf([reply]);

                return Assert.Single(ForwardPayload.Frames(ForwardPayload.WriteReply, reply.CorrelationId, reply.StreamSequence, body[..^1]));

            // Piece declares no index.
            case "a refusal for a unique index the entity type does not declare":
                return WithBody(reply, ForwardPayload.Refusal(LatticeErrorEnum.UniqueConstraintViolation, "Taken.", null, null, null, indexId: 1));

            case "a refusal for a unique index without the index":
                return WithBody(reply, ForwardPayload.Refusal(LatticeErrorEnum.UniqueConstraintViolation, "Taken.", null, null, null));

            case "another refusal with a unique index":
                return WithBody(reply, ForwardPayload.Refusal(LatticeErrorEnum.DuplicateKey, "Taken.", null, null, null, indexId: 1));

            default:
                throw new ArgumentOutOfRangeException(nameof(damage), damage, "No such damage.");
        }
    }

    private static WireFrame WithBody(WireFrame reply, byte[] body) =>
        Assert.Single(ForwardPayload.Frames(ForwardPayload.WriteReply, reply.CorrelationId, reply.StreamSequence, body));
}
