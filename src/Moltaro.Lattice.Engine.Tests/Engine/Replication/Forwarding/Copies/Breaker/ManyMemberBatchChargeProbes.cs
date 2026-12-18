using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies.Breaker;

// Probes of the breaker, target 4. A batch of 3,000 members, whose request refers to 3,000 roots, outlives its reply
// while its sender still owns it: after a commit whose last send has not completed, and after a refusal at its first
// frame while its other frames are still sent. The child then charges the request alone, its body; the memory the
// process frees when the request is let go is held against that charge (storage-and-maintenance.md, "The memory
// budget"), beside the headers of the arrays of the roots, whose encoded length is what is charged for them, and the
// arrays the shared array pools drop between the two measures, which are not the request's (SharedPoolArrays); the
// child returns to rest with the roots let go. The memory is measured in a process of its own: in one that ran other
// tests, their arrays age in the shared pools, which drop them at the collections of the measures, those of a pool of
// an element type SharedPoolArrays cannot size among them, and their threads end and let go of what they held unseen.
[Collection<WholeProcessAllocationCollection>]
public sealed class ManyMemberBatchChargeProbes
{
    private const int Members = 3_000;

    // What the request may hold beside its charge and what the process frees with it beside the request: the call, the
    // message and their small objects, and the noise of a quiet process between two full collections.
    private const long Tolerance = 32 * 1024;

    // What the console runner of xUnit reports when it ran the two cases of the measurement and both passed.
    private const string BothCasesPassed = "Total: 2, Errors: 0, Failed: 0, Skipped: 0, Not Run: 0";

    // How long the process of the measurement may run before it is killed: it finds the tests of this assembly and runs
    // both cases, in two to five seconds on a workstation (Windows x64, Release and Debug).
    private static readonly TimeSpan MeasurementTimeout = TimeSpan.FromMinutes(2);

    private readonly HeldEngineCallback _held = new();

    private int _requestFrames;

    private int _stopFrame = -1;

    private long _body = -1;

    [Fact]
    public async Task A_request_of_3000_members_that_outlives_its_reply_is_charged_for_what_it_holds_and_returns_to_rest()
    {
        var (exitCode, output) = await TestApplication.RunAloneAsync(
            $"{typeof(ManyMemberBatchChargeProbes).FullName}.{nameof(A_request_of_3000_members_that_outlives_its_reply_is_charged_for_what_it_holds_and_returns_to_rest_measured_where_nothing_else_runs)}", MeasurementTimeout);

        Assert.True(exitCode == 0 && output.Contains(BothCasesPassed, StringComparison.Ordinal), $"The measurement in a process of its own ended with the exit code {exitCode}. Its output:{Environment.NewLine}{output}");
    }

    // The measurement, which the test above runs in a process of its own and no ordinary run executes (see the class).
    [Theory(Explicit = true)]
    [InlineData("reply")]
    [InlineData("refusal at the first frame")]
    public async Task A_request_of_3000_members_that_outlives_its_reply_is_charged_for_what_it_holds_and_returns_to_rest_measured_where_nothing_else_runs(string end)
    {
        var refused = end != "reply";
        await using var master = refused
            ? await OpenAsync(4L * Segment, new CountingNativeAllocator(), listen: true)
            : await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var allocator = new CountingNativeAllocator();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            ChildSocketSend = SendAsync,
        });
        var idle = ExpectAtRest(child, allocator).Charged;
        var members = Enumerable.Range(2, Members).Select(id => Patterned(id, refused ? 6_000 : 100)).ToArray();
        var batch = child.CreateWriteBatch();
        foreach (var member in members)
        {
            batch.Insert(member);
        }

        var roots = Watch(batch, out var rootHeaders);
        Assert.True(child.Budget.Charged > idle);
        _stopFrame = refused ? 1 : int.MaxValue;

        Task<LatticeWriteResult> writing;
        long heldLive;
        long heldCharge;
        long trimmedBefore;
        long unsizedBefore;
        using var pools = new SharedPoolArrays();
        using (_held)
        {
            writing = batch.CommitAsync().AsTask();
            await _held.ReachedAsync();
            if (refused)
            {
                var refusal = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
                Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
            }
            else
            {
                await writing.WaitAsync(Bound);
            }

            await Eventually.HoldsAsync(() =>
            {
                var held = child.InspectHeld();
                return held.Charged == Inventory(held) + held.Headroom + _body;
            }, "Once the reply has come, the child does not charge exactly the body of the request its sender owns.");

            trimmedBefore = pools.Trimmed;
            unsizedBefore = pools.UnsizedTrims;
            (heldLive, heldCharge) = Measure(master, child);
        }

        if (refused)
        {
            await Eventually.HoldsAsync(() =>
            {
                var held = child.InspectHeld();
                return held.Charged == Inventory(held) + held.Headroom;
            }, "The child did not release the request once its send ended.");
            Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        }
        else
        {
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            Assert.True(members[^1].Data.AsSpan().SequenceEqual(master.Set<PieceSchema.Piece>().Get(members[^1].Id)?.Data));
        }

        ExpectAtRest(child, allocator);
        Assert.Equal(0, Collect(roots));
        var (restLive, restCharge) = Measure(master, child);
        var freed = heldLive - restLive;
        var released = heldCharge - restCharge;
        var trimmed = pools.Trimmed - trimmedBefore;
        Assert.True(freed <= released + rootHeaders + trimmed + Tolerance,
            $"Letting go of the request of {Members} members freed {freed:N0} bytes of the process; the nodes released {released:N0}, the body of the request {_body:N0}, the headers of the arrays of its roots are {rootHeaders:N0}, and the shared pools let go of {trimmed:N0} and of {pools.UnsizedTrims - unsizedBefore} arrays of a pool SharedPoolArrays cannot size.");
        GC.KeepAlive(batch);
        GC.KeepAlive(members);
    }

    // The live bytes of the process and the charges of both nodes, with the request held or let go: after a commit the
    // master lets go of the transaction it delivered once the child acknowledges it.
    private static (long Live, long Charge) Measure(EngineDatabase master, EngineDatabase child) =>
        (RetainedBytes.Measure(), master.Budget.Charged + child.Budget.Charged);

    // The first request passes until the frame of its stop, held before it is sent, or, with no such frame, until its
    // last frame, whose send is held once its bytes are passed.
    private async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        if (TakeRequestFrame(bytes) is { } endsABody)
        {
            if (_requestFrames - 1 == _stopFrame)
            {
                await _held.HoldAsync();
            }
            else if (endsABody && _stopFrame == int.MaxValue)
            {
                await LoopbackLink.SendAsync(socket, bytes, cancellationToken);
                await _held.HoldAsync();
                return bytes.Length;
            }
        }

        await LoopbackLink.SendAsync(socket, bytes, cancellationToken);
        return bytes.Length;
    }

    // Counts a frame of the first request among the bytes, takes the length of its body from the first, and says whether
    // it ends the body; null when the bytes hold none. Apart from SendAsync, whose locals a Debug build keeps across its
    // hold, so that no copy of a frame stays alive while the request is measured.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool? TakeRequestFrame(ReadOnlyMemory<byte> bytes)
    {
        var request = WireFrame.TakeAll(bytes.Span).Find(frame => frame.Kind == FrameKindEnum.WriteRequest && frame.CorrelationId == 1);
        if (request is null)
        {
            return null;
        }

        if (_requestFrames++ == 0)
        {
            _body = (long)BinaryPrimitives.ReadUInt64LittleEndian(request.Payload);
        }

        return request.EndsABody;
    }

    // A weak reference to every array of the roots the builder exported, and the bytes of those arrays beside the
    // encoded roots: their headers and alignment, and what a piece holds beyond its root.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> Watch(ILatticeWriteBatch batch, out long headers)
    {
        var watched = new List<WeakReference>();
        headers = 0;
        foreach (var operation in ((WriteBatch)batch).OperationArray)
        {
            foreach (var memory in operation.Root)
            {
                Assert.True(MemoryMarshal.TryGetArray(memory, out var segment));
                watched.Add(new WeakReference(segment.Array));
                headers += RuntimeLayout.ArrayBytes(typeof(byte), segment.Array!.Length) - segment.Count;
            }
        }

        return watched;
    }

    private static int Collect(List<WeakReference> arrays)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        return arrays.Count(array => array.IsAlive);
    }

    private static PieceSchema.Piece Patterned(long id, int data)
    {
        var piece = PieceSchema.Of(id, 8, data: data);
        for (var index = 0; index < data; index++)
        {
            piece.Data![index] = (byte)((index * 31) + id);
        }

        return piece;
    }
}
