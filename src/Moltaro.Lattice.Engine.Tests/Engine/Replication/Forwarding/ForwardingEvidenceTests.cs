using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// Let the follower decide on already validated evidence while the timer is silent.
// A matching reply is required even if replication has already applied the write.
public sealed class ForwardingEvidenceTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_reply_is_timely_only_if_the_child_decides_before_the_deadline(int offset)
    {
        var time = new ControlledTime();
        using var decision = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildEvidenceDecision = _ => decision.Hold(),
        });
        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();

        // Taken before the loss: the child comes back at once, and then follows its master in another task.
        var following = child.FollowingTask!;
        using (decision)
        {
            await decision.ReachedAsync(writing);
            Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
            Assert.False(writing.IsCompleted);
            time.Advance(Interval + TimeSpan.FromTicks(offset));
        }

        if (offset < 0)
        {
            var result = await writing.WaitAsync(Bound);
            Assert.Equal(master.Position, result.Position);
            Assert.Equal(result.Position, child.Position);
        }
        else
        {
            await ExpectFailureAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
            await following.WaitAsync(Bound);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closed_proves_non_execution_only_for_the_calls_still_in_time(bool sameDeadline)
    {
        var time = new ControlledTime();
        var signs = new SignsOfLife();
        using var decision = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var relay = FrameRelay.Start(link.Address);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            DeliveryTime = time,

            // Apart: the calls age to a tick while no sign of life comes due.
            ChildSilenceTime = signs.Time,
            BeforeChildSendAdmission = signs.Sending,
            BeforeChildEvidenceDecision = id =>
            {
                if (id == 0)
                {
                    decision.Hold();
                }
            },
        });
        await link.HoldOnceAcknowledgedAsync();
        var pieces = child.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        if (!sameDeadline)
        {
            time.Advance(Tick);
        }

        var second = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
        // The relay sees both complete requests. The link behind it withholds
        // their bytes from the master while still passing its Closed frame.
        await link.HeldAsync();
        await Eventually.HoldsAsync(() => relay.FromChild.Count(frame => frame.Kind == FrameKindEnum.WriteRequest
            && frame.EndsABody) == 2, "The child did not send both requests.");

        // The sender reads the clock after a send too: it would take the reading that belongs to the decision.
        await signs.WaitsAfterTheLastSendAsync();
        Assert.Empty(master.Set<PieceSchema.Piece>().Enumerate());
        var closing = master.CloseAsync().AsTask();
        try
        {
            await decision.ReachedAsync();
            time.Advance(sameDeadline ? Interval : Interval - Tick);
            time.OnNextTimestamp(() => time.Advance(Tick));
            decision.Release();
            await ExpectFailureAsync(first, LatticeErrorEnum.IndeterminateOutcome);
            await ExpectFailureAsync(second, sameDeadline ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable);
            await ReplicationNodes.PausesAsync(child, time);
        }
        finally
        {
            decision.Release();
            link.Release();
            await closing.WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task Reversed_refusals_end_the_matching_requests_and_retire_the_only_deadline()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var original = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        WireFrame? held = null;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.WriteReply)
            {
                return [frame];
            }

            if (held is null)
            {
                held = frame;
                return [];
            }

            return [frame.WithStreamSequence(held.StreamSequence), held.WithStreamSequence(frame.StreamSequence)];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs { DeliveryTime = time });
        var pieces = child.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 16)).AsTask();
        await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply),
            "The duplicate insert did not reach the master.");
        time.Advance(Interval / 2);
        var second = pieces.ReplaceAsync(PieceSchema.Of(2, 8)).AsTask();
        await ExpectFailureAsync(first, LatticeErrorEnum.DuplicateKey);
        await ExpectFailureAsync(second, LatticeErrorEnum.NotFound);
        Assert.Equal(original.Position, master.Position);
        await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "One of the answers left a deadline behind.");
        time.Advance(2 * Interval);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(child.FollowingTask!.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_later_refusal_stands_while_the_first_reply_is_missing_even_at_the_first_deadline(bool firstExpired)
    {
        var time = new ControlledTime();
        using var decision = new HeldEngineCallback();
        using var completion = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var omitted = 0UL;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind == FrameKindEnum.WriteReply && frame.CorrelationId == 1)
            {
                omitted++;
                return [];
            }

            return [frame.WithStreamSequence(frame.StreamSequence - omitted)];
        });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildEvidenceDecision = id =>
            {
                if (id == 2)
                {
                    decision.Hold();
                }
            },
            // The sender checks the deadline again when a send completes, and that check may end the link
            // first. Hold the completion of the second send so that only the decision sees the moved clock.
            ChildSocketSend = async (socket, bytes, cancellationToken) =>
            {
                await LoopbackLink.SendAsync(socket, bytes, cancellationToken);
                if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest && frame.CorrelationId == 2))
                {
                    await completion.HoldAsync();
                }

                return bytes.Length;
            },
        });
        var sequence = master.Position.Sequence + 1;
        var pieces = child.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await Eventually.HoldsAsync(() => Acknowledged.By(relay).Contains(sequence), "The child did not acknowledge the write.");
        Assert.Equal(master.Position, child.Position);
        Assert.Equal(8, pieces.Get(1L)?.Name.Length);
        Assert.False(first.IsCompleted);

        time.Advance(Interval / 2);
        var unrelated = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));
        await Eventually.AtAsync(child, unrelated.Position);
        var update = pieces.CreateUpdate(2L);
        update.Assign("Name", "missing");
        var second = update.CommitAsync().AsTask();
        using (completion)
        {
            using (decision)
            {
                await completion.ReachedAsync(second);
                await decision.ReachedAsync(second);
                time.Advance(firstExpired ? Interval / 2 : (Interval / 2) - Tick);
            }

            await ExpectFailureAsync(second, LatticeErrorEnum.NotFound);
            if (firstExpired)
            {
                time.DeliverDueTimers();
            }
            else
            {
                Assert.False(first.IsCompleted);
                Assert.Equal(0, time.DeliverDueTimers());
                time.Advance(Tick);
                Assert.Equal(1, time.DeliverDueTimers());
            }

            await ExpectFailureAsync(first, LatticeErrorEnum.IndeterminateOutcome);
        }

        await ReplicationNodes.PausesAsync(child, time);
        Assert.Equal(unrelated.Position, master.Position);
        Assert.Equal(8, master.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        Assert.Equal(2, relay.FromChild.Count(frame => frame.Kind == FrameKindEnum.WriteRequest));
    }
}
