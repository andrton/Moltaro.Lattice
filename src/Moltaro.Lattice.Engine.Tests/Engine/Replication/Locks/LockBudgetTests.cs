using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.Engine.Tests.Replication.Locks.LockCodecTests;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockBudgetTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_ends_charge_large_names_until_a_reset_before_or_after_delivery(bool cutBeforeDelivery)
    {
        const int Count = 8;
        var allocator = new CountingNativeAllocator();
        var delivery = new ControlledTime();
        using var held = new HeldEngineCallback();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var alone = master.Budget.Charged;
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(relay.Address, new EngineTestInputs
        {
            Allocator = allocator,
            DeliveryTime = delivery,
            DisableBackgroundMaintenance = true,
            BeforeChildSendAdmission = bytes =>
            {
                if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == Request))
                {
                    held.Hold();
                }
            },
        });
        await WaitForAcknowledgementAsync(master);
        var idle = ExpectAtRest(child, allocator).Charged;
        var connected = master.Budget.Charged;
        var calls = new Task<ILatticeLockHandle>[Count];
        var losses = new List<CancellationToken>();
        using (held)
        {
            for (var index = 0; index < Count; index++)
            {
                var name = new string((char)('a' + index), NameBytes);
                calls[index] = child.Locks.AcquireExclusiveAsync(name).AsTask();
                if (index == 0)
                {
                    await held.ReachedAsync(calls[index]);
                }
            }

            const long Names = Count * NameBytes * sizeof(char);
            Assert.False(held.HasContinued);
            Assert.DoesNotContain(relay.FromChild, frame => frame.Kind == Request);
            Assert.True(child.Budget.Charged - idle >= Names);
            Assert.Equal(connected, master.Budget.Charged);
            if (!cutBeforeDelivery)
            {
                held.Release();
                var owners = await Task.WhenAll(calls).WaitAsync(Bound);
                losses.AddRange(owners.Select(owner => owner.LockLostToken));
                Assert.True(master.Budget.Charged - connected >= Names);
                Assert.True(child.Budget.Charged - idle >= Names);
            }

            relay.Cut();
        }

        await DisconnectedAsync(child);
        await PausesAsync(child, delivery);
        foreach (var call in calls)
        {
            if (cutBeforeDelivery)
            {
                await ErrorAsync(call, LatticeErrorEnum.Unavailable);
            }
            else
            {
                await (await call).DisposeAsync().AsTask().WaitAsync(Bound);
            }
        }

        Assert.All(losses, token => Assert.True(token.IsCancellationRequested));
        await ConnectionProbe.NoneAsync(master);
        await Eventually.HoldsAsync(() => master.Budget.Charged == alone, "The master kept part of the ended link.");
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "FrameConnection");
    }

    [Fact]
    public async Task A_stopped_master_send_charges_the_queue_of_busy_replies_until_they_leave()
    {
        var clock = new ControlledTime();
        using var held = new HeldEngineCallback();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            OperationTime = clock,
            BeforeMasterSend = async (bytes, _) =>
            {
                if (WireFrame.TakeAll(bytes.Span).Any(frame => IsReply(frame, LockReplyKindEnum.Busy)))
                {
                    await held.HoldAsync();
                }
            },
        });
        await using var child = await OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        await WaitForAcknowledgementAsync(master);
        await using var owner = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var idle = master.Budget.Charged;
        using var sample = new CancellationTokenSource();
        var waiting = await QueueAsync(child, clock, cancellationToken: sample.Token);
        var markerBytes = master.Budget.Charged - idle;
        await sample.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        await Eventually.HoldsAsync(() => master.Budget.Charged == idle, "The sample waiter kept its budget.");

        using var cancel = new CancellationTokenSource();
        Task<ILatticeLockHandle> marker;
        var first = child.Locks.TryAcquireSharedAsync(Team).AsTask();
        var more = new Task<ILatticeLockHandle?>[128];
        using (held)
        {
            await held.ReachedAsync(first);
            var sending = master.Budget.Charged;
            for (var index = 0; index < more.Length; index++)
            {
                more[index] = child.Locks.TryAcquireSharedAsync(Team).AsTask();
            }

            // This wait starts after the master has processed the whole burst.
            // Deduct its charge. Each reply needs at least its kind and its id.
            marker = await QueueAsync(child, clock, cancellationToken: cancel.Token);
            var minimum = more.Length * (sizeof(byte) + sizeof(ulong));
            Assert.True(master.Budget.Charged - sending - markerBytes >= minimum,
                "The master's reply backlog consumed no budget beyond the stopped send.");
            Assert.False(held.HasContinued);
            Assert.False(first.IsCompleted);
            Assert.All(more, call => Assert.False(call.IsCompleted));
        }

        Assert.Null(await first.WaitAsync(Bound));
        Assert.All(await Task.WhenAll(more).WaitAsync(Bound), Assert.Null);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => marker.WaitAsync(Bound));
        await Eventually.HoldsAsync(() => master.Budget.Charged == idle, "The drained reply queue kept its budget.");
    }

    [Fact]
    public async Task A_finished_retry_still_charges_its_registration_until_the_original_settles()
    {
        var timeout = TimeSpan.FromSeconds(2);
        var storage = new HeldPersistence();
        await using var nodes = await ForwardingNodes.OpenAsync(persistence: storage, admissionTimeout: timeout);
        await WaitForAcknowledgementAsync(nodes.Master);
        await using (var holder = await OpenChildAsync(nodes.Master.ListenUri!, new EngineTestInputs { Time = new StillTime() }))
        {
            await using var owner = await holder.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            try
            {
                var original = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
                await storage.NextAsync();
                var id = nodes.LastOperation;
                var pieces = holder.Set<PieceSchema.Piece>();
                var before = nodes.Master.Budget.Charged;
                for (var count = 1; count <= 4; count++)
                {
                    var arms = nodes.Time.ArmCount;
                    var retry = pieces.InsertAsync(PieceSchema.Of(1, 8), id).AsTask();
                    await nodes.ExpectDeadlineArmedAsync(retry, arms);
                    Advance(nodes.Time, timeout);
                    await ErrorAsync(retry, LatticeErrorEnum.IndeterminateOutcome);
                    Assert.False(original.IsCompleted);
                    Assert.True(nodes.Master.Budget.Charged - before >= count * IntPtr.Size);
                }

                var release = owner.DisposeAsync().AsTask();
                Assert.False(release.IsCompleted);
                storage.ReleaseAll();
                await original.WaitAsync(Bound);
                await release.WaitAsync(Bound);
            }
            finally
            {
                storage.ReleaseAll();
            }
        }

        await Eventually.HoldsAsync(() => ConnectionProbe.Count(nodes.Master) == 1, "The holder never disconnected.");
        await WaitForAcknowledgementAsync(nodes.Master);
        nodes.ExpectAtRest();
    }
}
