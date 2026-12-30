using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// The master charges a forwarded batch for the count of members its head announces right after the head, before it
// allocates or decodes anything for them, and not again when the request registers. The charge is taken at once if
// it fits, waits only for memory that will be reclaimed, and is otherwise refused at once with Memory
// (docs/decisions/write-admission.md, "Master writes under memory pressure"). The batches delete records of
// MarkedRoot, absent but for "code"; the tests read the bytes the whole process allocates, so they run alone.
[Collection<WholeProcessAllocationCollection>]
public sealed class ForwardedBatchHeadTests
{
    private const long Limit = 4L * Segment;

    // The limit of the masters of the boundary: low enough that the most members that fit beside the charge at rest
    // arrive in one frame, so that the master holds the whole request when it reads the head.
    private const long Near = 2L * Segment;

    // The most members whose charge fits in Limit, from the constants of the charge: UnitBytes(Within) is at most Limit,
    // UnitBytes(Within + 1) above it.
    private static readonly int Within = (int)((Limit - BatchInputCharge.PerUnitBytes) / BatchInputCharge.PerMemberBytes);

    [Fact]
    public async Task A_batch_head_announcing_more_members_than_MemoryLimit_can_hold_is_refused_with_Memory_before_an_array_for_them_is_allocated()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await OpenAsync(allocator, Limit);
        using var peer = await ConnectAsync(master);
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
        await ComesToRestAsync(master);
        ExpectAtRest(master, allocator);

        await peer.SendRequestAsync(2, LoadedPeer.DeleteOfCode());
        var deleted = await peer.ReceiveReplyAsync(2);
        Assert.Null(deleted.Refusal);
        Assert.True(deleted.Changed);
    }

    [Fact]
    public async Task A_batch_head_announcing_the_most_members_that_fit_beside_the_charge_at_rest_is_admitted_and_executed()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await OpenAsync(allocator, Near);
        using var peer = await ConnectAsync(master);
        var count = MostThatFit(peer, Near - AtRest(master, allocator));

        await peer.SendRequestAsync(1, DeletesEndingWithCode(count));
        var reply = await peer.ReceiveReplyAsync(1);

        Assert.Null(reply.Refusal);
        Assert.True(reply.Changed);
        Assert.Null(LoadedPeer.RevisionOfCode(master));
        ExpectAtRest(master, allocator);
    }

    [Fact]
    public async Task A_batch_head_announcing_one_member_more_than_fits_beside_the_charge_at_rest_is_refused_with_Memory_before_an_array_for_them_is_allocated()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await OpenAsync(allocator, Near);
        using var peer = await ConnectAsync(master);
        var count = MostThatFit(peer, Near - AtRest(master, allocator)) + 1;
        var frames = peer.RequestFrames(1, DeletesEndingWithCode(count));
        Assert.Single(frames);
        var position = master.Position;
        var revision = LoadedPeer.RevisionOfCode(master);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        await peer.Peer.SendAsync(frames[0]);
        var reply = await peer.ReceiveReplyOrTheEndAsync(1);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.NotNull(reply);
        var refusal = Assert.IsType<LatticeException>(reply.Refusal);
        Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
        Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
        var array = (long)count * Unsafe.SizeOf<BatchMember>();
        Assert.True(allocated < array, $"A refused head of {count} members made the process allocate {allocated} bytes; their array takes {array}.");
        Assert.Equal(position, master.Position);
        Assert.Equal(revision, LoadedPeer.RevisionOfCode(master));
        await ComesToRestAsync(master);
        ExpectAtRest(master, allocator);

        await peer.SendRequestAsync(2, LoadedPeer.DeleteOfCode());
        var deleted = await peer.ReceiveReplyAsync(2);
        Assert.Null(deleted.Refusal);
        Assert.True(deleted.Changed);
    }

    // The charge the request holds when it registers is the pieces of its body, its registration and the charge of its
    // count, taken once; registering takes nothing more.
    [Fact]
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
        using var peer = await ConnectAsync(master);
        var frames = peer.RequestFrames(1, DeletesOfAbsent(Count));
        ExpectAtRest(master, allocator);
        var charged = master.Budget.Charged;

        foreach (var frame in frames)
        {
            await peer.Peer.SendAsync(frame);
        }

        var reply = await peer.ReceiveReplyAsync(1);

        Assert.Null(reply.Refusal);
        Assert.Equal(charged + HeldFor(frames, Count), atRegistration);
        Assert.Equal(atRegistration, afterRegistration);
        ExpectAtRest(master, allocator);
    }

    // A master of MarkedRoot that holds "code", with the memory limit given, which reads the charge of its budget
    // before and after a forwarded request registers when the test asks.
    private static Task<EngineDatabase> OpenAsync(CountingNativeAllocator allocator, long limit, Action? before = null, Action? after = null) =>
        LoadedPeer.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = MarkedRoot.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            MemoryLimit = limit,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeForwardedRegistration = before is null ? null : _ => before(),
            AfterForwardedRegistration = after is null ? null : (_, _) => after(),
        });

    // A peer that has loaded the master, connected once the master holds nothing more for the child whose Hello it
    // sends: the master lets go of that child's connection only once it sees the child go, and a charge read before
    // is not the charge at rest.
    private static async Task<LoadedPeer> ConnectAsync(EngineDatabase master) =>
        await LoadedPeer.ConnectAsync(master, await Handshake.RecordSettledAsync(master));

    // The charge of the master at rest, nothing else in flight.
    private static long AtRest(EngineDatabase master, CountingNativeAllocator allocator)
    {
        ExpectAtRest(master, allocator);
        return master.Budget.Charged;
    }

    // The most members a batch head can announce within the room given beside the charge at rest, the request in one
    // frame.
    private static int MostThatFit(LoadedPeer peer, long room)
    {
        var count = (int)((room - BatchInputCharge.PerUnitBytes) / BatchInputCharge.PerMemberBytes);
        while (HeldFor(OneFrame(peer, count), count) > room)
        {
            count--;
        }

        return count;
    }

    // What the master holds for a request once it has read its head. Each term follows its rule: the piece of each frame,
    // after the announced length in the first, docs/design/milestone-1-engine-contract.md, "The requests of a child on
    // the master"; the registration and the charge of the count, docs/design/storage-and-maintenance.md, "The memory
    // budget", taken at the head, docs/decisions/write-admission.md, "Master writes under memory pressure".
    private static long HeldFor(List<WireFrame> frames, int count)
    {
        var pieces = frames.Select((frame, index) => MemoryBudget.ArrayBytes<byte>(frame.Payload.Length - (index == 0 ? sizeof(ulong) : 0))).Sum();

        return pieces + LockBudget.RegistrationBytes + BatchInputCharge.UnitBytes(count);
    }

    private static List<WireFrame> OneFrame(LoadedPeer peer, int count)
    {
        var frames = peer.RequestFrames(1, DeletesEndingWithCode(count));
        Assert.Single(frames);

        return frames;
    }

    // A batch of deletes of records the master does not hold.
    private static byte[] DeletesOfAbsent(int count) =>
        ForwardPayload.BatchRequest([.. Enumerable.Range(0, count).Select(place =>
            (ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf($"absent{place}"), Array.Empty<byte>()))]);

    // A batch of the count of members given whose last member deletes "code", so that its execution shows.
    private static byte[] DeletesEndingWithCode(int count) =>
        ForwardPayload.BatchRequest([.. Enumerable.Range(0, count).Select(place =>
            (ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf(place == count - 1 ? "code" : $"absent{place}"), Array.Empty<byte>()))]);
}
