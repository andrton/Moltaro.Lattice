using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Capacity;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

public sealed class ChildReusableCapacityTests
{
    // The seed of the child's hashes is drawn at its open, unless a case gives one. The seed given makes the
    // child's load grow the overflow pages of its primary index, so that the array they replace waits for the
    // reads when the child comes to rest. Background maintenance is off, so each inventory at rest is taken
    // after a drain of the retirement: it then holds no array that waits for the reads.
    [Theory]
    [InlineData(LatticeLimitEnum.Memory, false, null)]
    [InlineData(LatticeLimitEnum.RootSlots, false, null)]
    [InlineData(LatticeLimitEnum.Memory, true, null)]
    [InlineData(LatticeLimitEnum.RootSlots, false, 16_975_194_365_423_769_395UL)]
    public async Task A_ready_child_resumes_after_maintenance_makes_its_required_capacity_available(
        LatticeLimitEnum limit, bool returnsSegment, ulong? childSeed)
    {
        var slots = limit == LatticeLimitEnum.RootSlots;
        var count = slots ? RootSlotBudgetTests.PageSlots - 1 : 1;
        var masterAllocator = new CountingNativeAllocator();
        await using var master = await OpenAsync(64L * Segment, masterAllocator, listen: true);
        if (!slots && !returnsSegment)
        {
            // Keep a compatible Binary directory class in use before the large slots fill the arena.
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8, data: 64_000));
        }
        else
        {
            await RootSlotBudgetTests.FillAsync(master, count);
        }
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var allocator = new CountingNativeAllocator();
        var paused = new TaskCompletionSource<ChildPressureSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        var memory = slots ? 16L * Segment : (returnsSegment ? 12L : 6L) * 1024 * 1024;
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound, memory),
            new EngineTestInputs
            {
                Allocator = allocator,
                Arena = returnsSegment ? new ArenaOptions { MemoryLimit = memory, ReservedSegments = 0 } : null,
                DisableBackgroundMaintenance = true,
                IndexSeed = childSeed,
                RootPageLimit = slots ? 1 : null,
                ObserveChildPressure = sample => paused.TrySetResult(sample),
            });

        var nativeSlots = new List<ArenaAddress>();
        var rootSlot = await MaintenanceStep.RunAfterAdmissionAsync(child, parts =>
        {
            if (slots)
            {
                return parts.Roots.Add(1);
            }

            while (parts.Arena.TryAllocatePrepared(65_536 - 32, BlockKindEnum.Value, new RootHandle(1, 1), out var address))
            {
                nativeSlots.Add(address);
            }

            Assert.NotEmpty(nativeSlots);
            return default;
        });
        var initial = child.Position;
        var before = child.Drained(() => ExpectAtRest(child, allocator));
        var grantCount = allocator.Obtained;
        var returnedCount = allocator.Returned;
        Assert.True(NativeBytes(before) > 0);
        Assert.Equal(returnsSegment ? 2L * Segment : Segment, NativeBytes(before));

        var source = master.Set<PieceSchema.Piece>();
        var local = child.Set<PieceSchema.Piece>();
        var key = count + 1L;
        var result = await source.InsertAsync(PieceSchema.Of(key, 8, data: slots ? null : 64_000)).AsTask().WaitAsync(Bound);
        var sequence = PositionSequence.Of(result.Position);
        var pressure = await paused.Task.WaitAsync(Bound);
        Assert.Equal(new ChildPressureSample(sequence, limit, false, 1), pressure);
        Assert.Equal(initial, child.Position);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        Assert.Null(local.Get(key));
        Assert.Equal(1L, local.Get(1L)?.Id);
        Assert.DoesNotContain(Acknowledged.By(relay), applied => applied >= sequence);

        _ = await MaintenanceStep.RunAfterAdmissionAsync(child, parts =>
        {
            if (slots)
            {
                parts.Roots.Release(rootSlot);
            }
            else if (returnsSegment)
            {
                var segment = nativeSlots.Max(address => address.Segment);
                var returned = nativeSlots.Where(address => address.Segment == segment).ToArray();
                Assert.Equal(64, returned.Length);
                foreach (var address in returned)
                {
                    parts.Arena.Free(address);
                    nativeSlots.Remove(address);
                }
            }
            else
            {
                parts.Arena.Free(nativeSlots[0]);
                nativeSlots.RemoveAt(0);
            }

            Assert.Equal(NativeBytes(before) - (returnsSegment ? Segment : 0), allocator.OutstandingBytes);
            return true;
        });
        await child.WaitForPositionAsync(result.Position, Bound);
        Assert.Equal(key, local.Get(key)?.Id);
        Assert.Equal(slots ? null : 64_000, local.Get(key)?.Data?.Length);
        Assert.Equal(grantCount + (returnsSegment ? 1 : 0), allocator.Obtained);
        Assert.Equal(returnedCount + (returnsSegment ? 1 : 0), allocator.Returned);
        await Settled.WaitAsync(master, child);
        var resumed = child.Drained(() => ExpectAtRest(child, allocator));
        Assert.Equal(NativeBytes(before), NativeBytes(resumed));
        if (slots)
        {
            // The one key more may grow the child's primary index by an overflow page, as the seed of its hashes
            // places the keys, which it may do: the arrays of that index are left out, and every other charge is
            // the one before the pause, to the byte.
            Assert.Equal(before.Charged - PrimaryIndexBytes(before), resumed.Charged - PrimaryIndexBytes(resumed));
        }

        _ = await MaintenanceStep.RunAfterAdmissionAsync(child, parts =>
        {
            foreach (var native in nativeSlots)
            {
                parts.Arena.Free(native);
            }

            return true;
        });
        OwnershipAudit.Expect(child);
    }

    private static long PrimaryIndexBytes(HeldMemory held) =>
        held.Arrays.Where(array => array.Owner == nameof(PrimaryIndex)).Sum(ArrayBytes);
}
