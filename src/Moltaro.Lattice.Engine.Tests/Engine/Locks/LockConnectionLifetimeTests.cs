using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

[Collection<ForcedGarbageCollectionCollection>]
public sealed class LockConnectionLifetimeTests
{
    [Fact]
    public async Task Repeated_cancellations_and_releases_leave_no_names_or_timers_on_live_connections()
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        using var caller = new CancellationTokenSource();
        var peer = new LockPeer(master.Position.History);
        var connection = Connect(master);
        var baseline = time.LiveTimers;
        // Drain the producer's scheduler before collecting. Otherwise this
        // continuation can run inline on the last release's call stack.
        var producer = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default);
        var watched = await Task.Factory.StartNew(() => ObserveAsync(connection, peer, caller.Token),
            CancellationToken.None, TaskCreationOptions.None, producer.ExclusiveScheduler).Unwrap().WaitAsync(Bound);
        producer.Complete();
        await producer.Completion.WaitAsync(Bound);
        Assert.False(peer.Client.TryDequeue(out _));
        await Eventually.HoldsAsync(() => time.LiveTimers == baseline && peer.Time.LiveTimers == 0,
            "The live pair kept a timer for a completed message.");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.All(watched, name => Assert.False(name.IsAlive));
        await caller.CancelAsync();
        Assert.False(peer.Client.TryDequeue(out _));
        GC.KeepAlive(caller);
        GC.KeepAlive(peer);
        connection.End();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<List<WeakReference>> ObserveAsync(
        MasterLockConnection connection, LockPeer peer, CancellationToken token)
    {
        var watched = new List<WeakReference>();
        for (var index = 0; index < 32; index++)
        {
            var name = $"department:{index}";
            watched.Add(new WeakReference(name));
            var holding = peer.Request(name, cancellationToken: token);
            peer.Client.Receive(await connection.AcceptAsync(await peer.NextAsync()));
            var held = await holding.WaitAsync(Bound);
            Assert.NotNull(held);

            using var cancel = new CancellationTokenSource();
            var another = new string(name.AsSpan());
            watched.Add(new WeakReference(another));
            var pending = peer.Request(another, timeout: Bound, cancellationToken: cancel.Token);
            var queued = connection.AcceptAsync(await peer.NextAsync()).AsTask();
            Assert.False(queued.IsCompleted);
            await cancel.CancelAsync();
            peer.Client.Receive(await connection.AcceptAsync(await peer.NextAsync()));
            peer.Client.Receive(await queued.WaitAsync(Bound));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));

            var release = held.DisposeAsync().AsTask();
            peer.Client.Receive(await connection.AcceptAsync(await peer.NextAsync()));
            await release.WaitAsync(Bound);
        }

        return watched;
    }

    [Fact]
    public async Task Repeated_loss_with_a_live_handle_and_a_queued_request_does_not_leave_a_waiter_or_timer()
    {
        var time = new ControlledTime();
        await using var master = await OpenAsync(time);
        var baseline = time.LiveTimers;
        for (var index = 0; index < 16; index++)
        {
            var peer = new LockPeer(master.Position.History);
            var connection = Connect(master);
            var pending = peer.Request();
            peer.Client.Receive(await connection.AcceptAsync(await peer.NextAsync()));
            var held = await pending.WaitAsync(Bound);
            Assert.NotNull(held);
            var lost = held.LockLostToken;
            var waiting = peer.Request(timeout: Bound);
            var queued = connection.AcceptAsync(await peer.NextAsync()).AsTask();
            Assert.False(queued.IsCompleted);

            peer.Client.End();
            connection.End();
            await ErrorAsync(waiting, LatticeErrorEnum.Unavailable);
            Assert.Equal(LockReplyKindEnum.Unavailable, (await queued.WaitAsync(Bound)).Kind);
            Assert.True(lost.IsCancellationRequested);
            await held.DisposeAsync();
            await using var next = await master.Locks.AcquireExclusiveAsync("team").AsTask().WaitAsync(Bound);
            await Eventually.HoldsAsync(() => time.LiveTimers == baseline && peer.Time.LiveTimers == 0,
                "The old connection kept a timer.");
        }
    }
}
