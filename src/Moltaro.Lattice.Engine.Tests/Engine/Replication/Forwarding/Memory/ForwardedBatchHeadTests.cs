using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The master charges a forwarded batch for the count of members its head announces right after the head, before it
// allocates or decodes anything for them, and the charge goes on with the request: it is not taken again when the
// request registers. A head whose count alone cannot fit in MemoryLimit, BatchInputCharge.UnitBytes(count) above
// it, is refused at once with the limit Memory. One whose count just fits is not: it waits for memory until its
// bound and ends Unavailable, not executed. The batches are deletes of absent records of MarkedRoot, which change
// nothing. The tests read the bytes the whole process allocates, so they run alone.
[Collection<WholeProcessAllocationCollection>]
public sealed class ForwardedBatchHeadTests
{
    private const long Limit = 4L * Segment;

    // The most members whose charge fits in Limit, from the constants of the charge: UnitBytes(Within) is at most Limit,
    // UnitBytes(Within + 1) above it.
    private static readonly int Within = (int)((Limit - BatchInputCharge.PerUnitBytes) / BatchInputCharge.PerMemberBytes);

    // Half of the hour a request of LoadedPeer has left: the bound of a forwarded write that waits on the master
    // (Writes.ForwardedDeadline).
    private static readonly TimeSpan Waiting = TimeSpan.FromHours(1) / 2;

    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task A_batch_head_announcing_more_members_than_MemoryLimit_can_hold_is_refused_with_Memory_before_an_array_for_them_is_allocated()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await OpenAsync(allocator, Limit);
        using var peer = await LoadedPeer.ConnectAsync(master);
        var count = Within + 1;
        Assert.True(BatchInputCharge.UnitBytes(Within) <= Limit && BatchInputCharge.UnitBytes(count) > Limit);
        var frames = peer.RequestFrames(1, DeletesOfAbsent(count));
        var position = master.Position;

        var before = GC.GetTotalAllocatedBytes(precise: true);
        foreach (var frame in frames)
        {
            await peer.Peer.SendAsync(frame);
        }

        var reply = await peer.ReceiveReplyOrTheEndAsync(1);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.NotNull(reply);
        var refusal = Assert.IsType<LatticeException>(reply.Refusal);
        Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
        Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
        var array = (long)count * Unsafe.SizeOf<BatchMember>();
        Assert.True(allocated < array, $"A refused head of {count} members made the process allocate {allocated} bytes; their array takes {array}.");
        Assert.Equal(position, master.Position);
        ExpectAtRest(master, allocator);

        await peer.SendRequestAsync(2, LoadedPeer.DeleteOfCode());
        var deleted = await peer.ReceiveReplyAsync(2);
        Assert.Null(deleted.Refusal);
        Assert.True(deleted.Changed);
    }

    // A head of Within members can fit in MemoryLimit, so it is not refused at once: it takes the path of a forwarded
    // write that waits for memory, for room this master never has, and ends at its bound, Unavailable and not executed.
    // The connection then serves the next request.
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task A_batch_head_announcing_as_many_members_as_MemoryLimit_can_hold_waits_for_memory_and_ends_Unavailable_at_its_bound()
    {
        var allocator = new CountingNativeAllocator();
        var time = new ControlledTime();
        await using var master = await OpenAsync(allocator, Limit, time: time);
        using var peer = await LoadedPeer.ConnectAsync(master);
        Assert.True(BatchInputCharge.UnitBytes(Within) <= Limit);
        var position = master.Position;
        var arms = time.ArmCount;

        await peer.SendRequestAsync(1, DeletesOfAbsent(Within));
        var replying = peer.ReceiveReplyAsync(1);
        await Eventually.HoldsAsync(() => replying.IsCompleted || time.ArmCount > arms, "The master armed no bound for the batch.");
        if (replying.IsCompleted)
        {
            Assert.Fail($"The master answered the batch at once: {(await replying).Refusal?.Message ?? "it executed it"}.");
        }

        var armed = time.ArmedTimers;
        time.Advance(Waiting - ForwardingNodes.Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.Equal(armed, time.ArmedTimers);
        Assert.False(replying.IsCompleted, "The master answered the batch before its bound.");

        time.Advance(ForwardingNodes.Tick);
        await Eventually.HoldsAsync(() =>
        {
            time.DeliverDueTimers();
            return replying.IsCompleted;
        }, "The batch did not end at its bound.");

        var refusal = Assert.IsType<LatticeException>((await replying).Refusal);
        Assert.Equal(LatticeErrorEnum.Unavailable, refusal.Error);
        Assert.Null(refusal.CommittedPosition);
        Assert.Equal(position, master.Position);
        ExpectAtRest(master, allocator);

        await peer.SendRequestAsync(2, LoadedPeer.DeleteOfCode());
        var deleted = await peer.ReceiveReplyAsync(2);
        Assert.Null(deleted.Refusal);
        Assert.True(deleted.Changed);
    }

    // The charge the request holds when it registers is the pieces of its body, its registration and the charge of its
    // count, taken once; registering takes nothing more.
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task The_charge_of_a_forwarded_batch_is_taken_for_its_count_before_it_registers_and_not_again_when_it_does()
    {
        const int Count = 100;
        var allocator = new CountingNativeAllocator();
        EngineDatabase? node = null;
        var atRegistration = 0L;
        var afterRegistration = 0L;
        await using var master = await OpenAsync(allocator, 64L * Segment,
            before: () => atRegistration = node!.Budget.Charged,
            after: () => afterRegistration = node!.Budget.Charged);
        node = master;
        using var peer = await LoadedPeer.ConnectAsync(master);
        var frames = peer.RequestFrames(1, DeletesOfAbsent(Count));
        ExpectAtRest(master, allocator);
        var charged = master.Budget.Charged;

        foreach (var frame in frames)
        {
            await peer.Peer.SendAsync(frame);
        }

        var reply = await peer.ReceiveReplyAsync(1);

        Assert.Null(reply.Refusal);
        var least = charged + BatchInputCharge.UnitBytes(Count) + LockBudget.RegistrationBytes;
        var pieces = frames.Sum(frame => MemoryBudget.ArrayBytes<byte>(frame.Payload.Length));
        Assert.InRange(atRegistration, least, least + pieces);
        Assert.Equal(atRegistration, afterRegistration);
        ExpectAtRest(master, allocator);
    }

    // A master of MarkedRoot that holds "code", with the memory limit given, which reads the charge of its budget
    // before and after a forwarded request registers when the test asks, and keeps the operation clock given.
    private static Task<EngineDatabase> OpenAsync(CountingNativeAllocator allocator, long limit, Action? before = null, Action? after = null,
        TimeProvider? time = null) =>
        LoadedPeer.OpenMasterAsync(new LatticeDatabaseOptions
        {
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = MarkedRoot.Schema,
            ListenUri = MasterAndChild.Loopback,
            MemoryLimit = limit,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            OperationTime = time,
            BeforeForwardedRegistration = before is null ? null : _ => before(),
            AfterForwardedRegistration = after is null ? null : (_, _) => after(),
        });

    // A batch of deletes of records the master does not hold.
    private static byte[] DeletesOfAbsent(int count) =>
        ForwardPayload.BatchRequest([.. Enumerable.Range(0, count).Select(place =>
            (ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf($"absent{place}"), Array.Empty<byte>()))]);
}
