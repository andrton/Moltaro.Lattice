using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// Drive the same pending queue as the two loops, without scheduling or a
// socket. Each order records its own expected outcome before observing it.
// A completed reply can still leave the sender in possession of the bytes.
public sealed class PendingRequestOrderTests
{
    [Theory]
    [InlineData(71)]
    [InlineData(103)]
    [InlineData(811)]
    public async Task Each_call_has_one_outcome_and_releases_its_body_once_whatever_the_order_of_events(int seed)
    {
        var random = new Random(seed);
        for (var turn = 0; turn < 12; turn++)
        {
            var time = new ControlledTime();
            var budget = new MemoryBudget();
            var lifecycle = new InstanceLifecycle(this);
            lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
            var options = new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, SlowPeerTimeout = Interval };
            var pending = new PendingRequests(options, lifecycle, new PositionClock(1, lifecycle, time), budget, new EngineTestInputs { DeliveryTime = time });
            using var ending = new CancellationTokenSource();
            pending.Start(ending);
            // Only cancellation needs the sender, to withdraw from this queue.
            // No loop runs and no code under test touches the link.
            var sender = new ChildSender(null!, pending, null);
            using var cancellation = new CancellationTokenSource();
            // A request head, into which the take writes the time the call has left.
            var body = new OutgoingMessage();
            ForwardEncoding.WriteStatusRequest(body, default);
            body.Complete();
            Assert.True(budget.TryReserve(body.BodyLength));
            var call = new ForwardedCall(body, entityType: null, attempted: null, sender, updates: null);
            var outcome = call.Outcome;
            Assert.True(pending.TryQueue(call, cancellation.Token));
            var stale = time.QueueNotification();
            var answer = new ForwardedReply(null, new LatticeException(LatticeErrorEnum.DuplicateKey, "Duplicate"), null);
            var taken = false;
            var sending = false;
            var withdrawn = false;
            var answered = false;
            var ended = false;
            string[] events = ["take", "cancel", "reply", "finish", "deadline", "close"];
            random.Shuffle(events);

            foreach (var step in events)
            {
                switch (step)
                {
                    case "take":
                        var next = pending.TakeNext();
                        if (withdrawn || ended)
                        {
                            Assert.Null(next);
                            break;
                        }

                        Assert.Same(call, next);
                        Assert.True(pending.AdmitSend(final: true));
                        taken = true;
                        sending = true;
                        break;
                    case "cancel":
                        await cancellation.CancelAsync();
                        withdrawn = !taken && !ended;
                        break;
                    case "reply" when taken && !ended:
                        pending.Answer(call, answer, null);
                        answered = true;
                        break;
                    case "finish" when sending:
                        pending.FinishSend();
                        sending = false;
                        break;
                    case "deadline":
                        time.Advance(Interval);
                        time.DeliverDueTimers();
                        ended = true;
                        break;
                    case "close":
                        lifecycle.TryClose();
                        pending.End();
                        ended = true;
                        break;
                }

                var decided = withdrawn || answered || ended;
                Assert.Equal(decided, outcome.IsCompleted);
                Assert.Equal(decided && !sending ? 0 : body.BodyLength, budget.Charged);
            }

            if (sending)
            {
                pending.FinishSend();
            }

            stale();
            pending.End();
            await pending.DisposeTimerAsync();
            Assert.Equal(0, pending.QueuedCount);
            Assert.Equal(0, time.LiveTimers);
            Assert.Equal(0, budget.Charged);
            if (withdrawn)
            {
                Assert.Equal(0UL, call.CorrelationId);
                Assert.True(outcome.IsCanceled);
            }
            else if (answered)
            {
                Assert.Equal(answer, await outcome.WaitAsync(Bound));
            }
            else
            {
                await ExpectFailureAsync(outcome, taken ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable);
            }
        }
    }
}
