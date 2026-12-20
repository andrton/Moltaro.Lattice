using Moltaro.Lattice.Engine.Delivery;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.Breaker;

// A sender checks the claims of the tail before a socket send only while no write holds the lock of the writes
// (DeliveryTail.EnsureCanSend); the write that holds it revokes an expired claim at its publication, or the tail's
// timer after it, and an acknowledgement at or past the deadline cannot renew a claim
// (docs/design/milestone-1-engine-contract.md, "Heartbeats"). Two cursors share a transaction: the idle one has
// acknowledged it, the late one has not, and its claim reaches SlowPeerTimeout while another thread holds the lock
// (HeldWrites).
public sealed class HeldLockClaimProbes
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // The publication takes the lock again as soon as the holder lets it go, as the write that held it publishes.
    [Fact]
    public async Task An_expired_claim_found_while_a_write_holds_the_lock_is_revoked_once_by_its_publication_and_the_idle_cursor_keeps_the_write()
    {
        using var tail = new TwoCursors();
        using (HeldWrites.Start(tail.Tail.Writes))
        {
            // The idle child's sender neither waits for the lock nor revokes the late claim.
            await Task.Run(() => tail.Tail.EnsureCanSend(tail.Idle)).WaitAsync(Bound);
            Assert.Equal(2, tail.Tail.CursorCount);
            Assert.Equal(0, tail.LateResets);
        }

        lock (tail.Tail.Writes)
        {
            Append(tail.Tail, 2, 1);
        }

        tail.Tail.Wake();

        tail.ExpectLateRevokedOnce();
        lock (tail.Idle.Gate)
        {
            Assert.True(tail.Tail.HasTransaction(tail.Idle), "The idle cursor lost the write published at the revocation.");
        }
    }

    // The test's clock delivers the tail's timer while the lock is held: its notification waits for the lock.
    [Fact]
    public async Task An_expired_claim_found_while_a_lock_holder_publishes_nothing_is_revoked_once_by_the_tails_timer_after_it()
    {
        using var tail = new TwoCursors();
        Task<int> expiring;
        using (HeldWrites.Start(tail.Tail.Writes))
        {
            expiring = Task.Run(tail.Time.DeliverDueTimers);

            await Task.Run(() => tail.Tail.EnsureCanSend(tail.Idle)).WaitAsync(Bound);
            Assert.Equal(0, tail.LateResets);
        }

        Assert.Equal(1, await expiring.WaitAsync(Bound));

        tail.ExpectLateRevokedOnce();
    }

    // Neither a publication nor the timer has revoked the late claim when its acknowledgement, received while the lock
    // was held, takes the lock as the receiver does (Capture.Acknowledge).
    [Fact]
    public async Task An_acknowledgement_received_while_a_write_holds_the_lock_and_taken_at_the_deadline_cannot_renew_the_expired_claim()
    {
        using var tail = new TwoCursors();
        Task<bool> acknowledging;
        using (HeldWrites.Start(tail.Tail.Writes))
        {
            acknowledging = Task.Run(() =>
            {
                bool accepted;
                lock (tail.Tail.Writes)
                {
                    accepted = tail.Tail.Acknowledge(tail.Late, 1);
                }

                tail.Tail.ResetRevoked();
                return accepted;
            });

            await Task.Run(() => tail.Tail.EnsureCanSend(tail.Idle)).WaitAsync(Bound);
        }

        Assert.False(await acknowledging.WaitAsync(Bound), "An acknowledgement at the deadline renewed an expired claim.");
        tail.ExpectLateRevokedOnce();
    }

    // A tail with the late and the idle cursor, transaction 1 sent to both and acknowledged by the idle one, and its
    // clock moved to the deadline of the late claim.
    private sealed class TwoCursors : IDisposable
    {
        private int _lateResets;

        private int _idleResets;

        public TwoCursors()
        {
            Tail = new DeliveryTail(1024 * 1024, Timeout, new Lock(), Time);
            lock (Tail.Writes)
            {
                Late = Tail.Subscribe(0, () => Interlocked.Increment(ref _lateResets));
                Tail.EndCapture(Late);
                Idle = Tail.Subscribe(0, () => Interlocked.Increment(ref _idleResets));
                Tail.EndCapture(Idle);
                Append(Tail, 1, 1);
                Late.Sent = 1;
                Idle.Sent = 1;
                Assert.True(Tail.Acknowledge(Idle, 1));
            }

            Tail.Wake();
            Time.Advance(Timeout);
        }

        public ControlledTime Time { get; } = new();

        public DeliveryTail Tail { get; }

        public DeliveryCursor Late { get; }

        public DeliveryCursor Idle { get; }

        public int LateResets => Volatile.Read(ref _lateResets);

        // The late claim is gone and was reset once; its acknowledgement and its sender are refused; the idle one stays.
        public void ExpectLateRevokedOnce()
        {
            Assert.Equal(1, Tail.CursorCount);
            Assert.Equal(1, LateResets);
            lock (Tail.Writes)
            {
                Assert.False(Tail.Acknowledge(Late, 1));
            }

            Assert.Throws<IOException>(() => Tail.EnsureCanSend(Late));
            Tail.EnsureCanSend(Idle);
            Tail.ResetRevoked();
            Assert.Equal(1, LateResets);
            Assert.Equal(0, Volatile.Read(ref _idleResets));
        }

        public void Dispose()
        {
            lock (Tail.Writes)
            {
                Tail.Unsubscribe(Idle);
            }
        }
    }
}
