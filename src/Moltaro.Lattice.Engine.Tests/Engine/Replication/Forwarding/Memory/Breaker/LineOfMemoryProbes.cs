using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// Probes of the breaker, target 3: the line of memory of the master with pieces of two connections (the brief,
// step 2, "A piece" and "The wake rule"; storage-and-maintenance.md, "The memory budget"). A piece that never fits
// holds the line only until its deadline, and the piece behind it then takes the room already free; a release one
// byte short of a piece does not wake it, and the byte that completes it does. The memory of the master is held
// by an array that leaves no room and by bytes the probe reserves and gives back.
public sealed class LineOfMemoryProbes
{
    private const long Big = 1_000;

    private const long Small = 1_001;

    // Holds the small piece and its write, not the first frame of the big request.
    private const long Room = 16 * 1024;

    private static readonly TimeSpan Apart = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task A_small_piece_behind_a_big_one_that_never_fits_commits_once_the_big_one_ends_at_its_deadline()
    {
        await using var nodes = await BreakerNodes.OpenAsync();
        var master = nodes.Master;
        await using var other = await nodes.OpenAnotherChildAsync(new ControlledTime());
        await nodes.StoreAsync(1);
        master.DrainRetired();
        var filler = 0L;
        IDisposable? full = null;

        try
        {
            Assert.True(master.Budget.TryReserveWithinLimit(Room), "No room for the bytes released later.");
            filler = Room;
            full = LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler += left;

            var big = other.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Big, 8, data: 2 * Protocol.MaxDataPayload)).AsTask();
            await JoinsAsync(nodes, big, 1);
            nodes.Time.Advance(Apart);
            var small = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Small, 8)).AsTask();
            await JoinsAsync(nodes, small, 2);
            Assert.True(nodes.PieceAttempts.First() > Room && nodes.PieceAttempts.Last() < Room,
                $"The pieces of {nodes.PieceAttempts.First()} and {nodes.PieceAttempts.Last()} bytes do not straddle the room of {Room}.");

            master.Budget.Release(Room);
            filler -= Room;

            nodes.Time.Advance(ForwardingNodes.Deadline - Apart - Tick);
            nodes.Time.DeliverDueTimers();
            Assert.False(big.IsCompleted, "The big piece ended before its deadline.");

            nodes.Time.Advance(Tick);
            await Eventually.HoldsAsync(() =>
            {
                nodes.Time.DeliverDueTimers();
                return big.IsCompleted;
            }, "The big piece did not end at its deadline.");
            var failure = await Assert.ThrowsAsync<LatticeException>(() => big);
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);

            var written = await small.WaitAsync(Bound);
            Assert.True(written.Changed);
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();
        }

        Assert.Null(master.Set<PieceSchema.Piece>().Get(Big));
        Assert.Equal(Small, master.Set<PieceSchema.Piece>().Get(Small)?.Id);
    }

    // The piece is followed by its write, which the bytes of the piece alone do not hold: once its piece is
    // reserved the write is refused for memory, which is not under test. What is, is the number of attempts.
    [Fact]
    public async Task A_release_one_byte_short_of_a_waiting_piece_does_not_wake_it_and_the_byte_that_completes_it_does()
    {
        await using var nodes = await BreakerNodes.OpenAsync();
        var master = nodes.Master;
        await nodes.StoreAsync(1);
        master.DrainRetired();
        var filler = 0L;
        IDisposable? full = null;

        try
        {
            Assert.True(master.Budget.TryReserveWithinLimit(Room), "No room for the bytes released later.");
            filler = Room;
            full = LeaveAbout(master, 0, out var left);
            Assert.True(master.Budget.TryReserveWithinLimit(left));
            filler += left;

            var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Small, 8)).AsTask();
            await JoinsAsync(nodes, writing, 1);
            var piece = nodes.PieceAttempts.Single();

            master.Budget.Release(piece - 1);
            filler -= piece - 1;
            Assert.Single(nodes.PieceAttempts);

            master.Budget.Release(1);
            filler -= 1;
            var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));

            Assert.Equal(LatticeErrorEnum.WriteRejected, failure.Error);
            Assert.Equal(LatticeLimitEnum.Memory, failure.Limit);
            Assert.Equal([piece, piece], nodes.PieceAttempts);
        }
        finally
        {
            master.Budget.Release(filler);
            full?.Dispose();
        }

        Assert.Null(master.Set<PieceSchema.Piece>().Get(Small));
        Assert.True((await nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Small, 8)).AsTask().WaitAsync(Bound)).Changed);
    }

    private static async Task JoinsAsync(BreakerNodes nodes, Task write, int attempts)
    {
        await Eventually.HoldsAsync(() => write.IsCompleted || (nodes.PieceAttempts.Count == attempts && nodes.Master.Budget.HasWaiter),
            "The piece of the request did not join the line of memory.");
        if (write.IsCompleted)
        {
            await write;
            Assert.Fail("The write ended instead of waiting for the memory of its piece.");
        }
    }
}
