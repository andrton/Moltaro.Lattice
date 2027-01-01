using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Storage.Allocation;

// The blocks of index nodes the arena holds for one delete (docs/design/storage-and-maintenance.md, "The reserve for one
// delete") when a delete can need more of them: as many more are held at once, whether the class is whole or a delete has
// blocks out, which come back to it as before. A raise that cannot be had, and one taken back, change nothing.
public sealed class RaisedHeldBlocksTests
{
    private const int Payload = 1_000;

    private const int Held = 4;

    private const int Raised = 10;

    private static readonly int BlockSize = Arena.BlockSizeFor(Payload);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Held)]
    public void Raise_adds_as_many_blocks_as_the_target_rises_and_those_a_delete_has_out_come_back(int taken)
    {
        using var arena = Arenas.Open();
        var ofDelete = HoldAndTake(arena, taken, out var node);

        Assert.True(arena.TryRaiseHeld(Payload, Raised, out var added));

        Assert.Equal(Raised - Held, added);
        Expect(arena, Raised, Raised - taken);

        // Each comes back to the blocks held, and the next one is free: the class is whole again.
        foreach (var block in ofDelete)
        {
            arena.Free(block);
        }

        Expect(arena, Raised, Raised);
        arena.Free(node);
        Expect(arena, Raised, Raised);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Raise_taken_back_leaves_the_blocks_as_they_were(int taken)
    {
        using var arena = Arenas.Open();
        var ofDelete = HoldAndTake(arena, taken, out _);
        var before = arena.Counters;

        Assert.True(arena.TryRaiseHeld(Payload, Raised, out var added));
        arena.LowerHeld(Payload, added);

        Expect(arena, Held, Held - taken);
        Assert.Equal(before, arena.Counters);

        foreach (var block in ofDelete)
        {
            arena.Free(block);
        }

        Expect(arena, Held, Held);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Raise_the_arena_cannot_hold_is_refused_and_leaves_the_blocks_as_they_were(int taken)
    {
        using var arena = new Arena(new ArenaOptions { SegmentSize = Arena.MaxBlockSize, MemoryLimit = 4L * Arena.MaxBlockSize, ReservedSegments = 0 }, new MemoryBudget());
        var ofDelete = HoldAndTake(arena, taken, out _);
        var before = arena.Counters;

        Assert.False(arena.TryRaiseHeld(Payload, 5L * Arena.MaxBlockSize / BlockSize, out var added));

        Assert.Equal(0, added);
        Expect(arena, Held, Held - taken);
        Assert.Equal(before.HeldBytes, arena.Counters.HeldBytes);
        Assert.Equal(before.PreparedBytes, arena.Counters.PreparedBytes);

        foreach (var block in ofDelete)
        {
            arena.Free(block);
        }

        Expect(arena, Held, Held);
    }

    [Fact]
    public void Class_without_a_node_takes_the_target_and_its_first_node_brings_the_blocks()
    {
        using var arena = Arenas.Open();
        arena.HoldNodeBlocks(Payload, 0);

        Assert.True(arena.TryRaiseHeld(Payload, Raised, out _));
        Expect(arena, Raised, 0);

        Allocate(arena);
        Expect(arena, Raised, Raised);
    }

    // The class holds its blocks, its one region has no free slot, and a delete has taken as many of the blocks as given.
    private static List<ArenaAddress> HoldAndTake(Arena arena, int taken, out ArenaAddress node)
    {
        arena.HoldNodeBlocks(Payload, Held);
        node = Allocate(arena);

        while (arena.RegionsWithFreeSlot[SizeClasses.IndexFor(Payload)] != 0)
        {
            Allocate(arena);
        }

        List<ArenaAddress> ofDelete = [];
        arena.Budget.OpenReserve();

        for (var block = 0; block < taken; block++)
        {
            ofDelete.Add(Allocate(arena));
        }

        arena.Budget.CloseReserve();
        Expect(arena, Held, Held - taken);

        return ofDelete;
    }

    private static ArenaAddress Allocate(Arena arena)
    {
        Assert.True(arena.TryAllocatePrepared(Payload, BlockKindEnum.IndexNode, default, out var node));

        return node;
    }

    private static void Expect(Arena arena, int target, int count)
    {
        var blocks = Assert.Single(arena.HeldBlocks.ToArray());

        Assert.Equal((target, count), (blocks.Target, blocks.Count));
        Assert.Equal((long)count * BlockSize, arena.Counters.HeldBytes);
    }
}
