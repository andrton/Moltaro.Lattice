using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a child closes at once in any phase of its return, ends every operation, and asks its master no more"
// and "what a lost child leaves at its master goes within the SlowPeerTimeout". The seed gives the failures and the
// moment of the close; the threads decide the phase it meets.
public sealed class ClosedAtAnyMomentProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Rounds = Number("LATTICE_BREAKER_ROUNDS", 12);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(3);

    // Far above what a close takes here, and below every timeout of the child that could end it instead.
    private static readonly TimeSpan CloseBound = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task A_child_closed_at_any_moment_of_its_losses_ends_with_everything_it_began_and_leaves_nothing_at_its_master()
    {
        await using var master = await DeliveryMaster.OpenAsync(timeout: PeerTimeout);
        await InsertAsync(master, 1);
        var phases = new SortedDictionary<string, int>();
        var longest = TimeSpan.Zero;

        for (var seed = FirstSeed; seed < FirstSeed + Rounds; seed++)
        {
            var random = new Random(seed);
            await using var link = FailingLink.Start(master.ListenUri!, seed, TimeSpan.FromMilliseconds(20));

            // Not disposed when the round fails: that would wait for the close that hangs.
            var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(6)), new EngineTestInputs());
            link.Fail();
            var begun = Enumerable.Range(0, 12).Select(number => Task.Run(() => OperateAsync(child, seed, number))).ToArray();
            await Task.Delay(TimeSpan.FromMicroseconds(random.Next(0, 60_000)));

            var status = child.GetLocalStatus();
            var phase = $"{status.Connection}/{status.Reason}";
            phases[phase] = phases.GetValueOrDefault(phase) + 1;
            var started = Stopwatch.GetTimestamp();
            var closing = child.CloseAsync().AsTask();
            await BoundedWait.ForAsync(closing, $"Seed {seed}: the close of a child that was {phase}", CloseBound);
            var took = Stopwatch.GetElapsedTime(started);
            longest = took > longest ? took : longest;
            await BoundedWait.ForAsync(Task.WhenAll(begun), $"Seed {seed}: what the closed child had begun", CloseBound);
            Assert.True(child.FollowingTask is null or { IsCompleted: true }, $"Seed {seed}: the closed child follows its master.");

            // That nothing asks any more is watched for a moment only, in which a loop would ask more than once. One connection
            // can still be on its way from before.
            var connections = link.Connections;
            await Task.Delay(40);
            Assert.True(link.Connections <= connections + 1, $"Seed {seed}: the closed child connected again.");
            await child.DisposeAsync();
        }

        output.WriteLine($"{Rounds} rounds, the longest close {longest.TotalMilliseconds:0} ms: {string.Join(", ", phases.Select(phase => $"{phase.Value} {phase.Key}"))}.");
        await MasterServesAsync(master, 0);
        await Eventually.HoldsAsync(() => Claims(master) == (0, 0),
            () => $"The master keeps {Claims(master)} claims and bytes.");
    }

    // Whatever comes of it: it has to end.
    private static async Task OperateAsync(EngineDatabase child, int seed, int number)
    {
        try
        {
            switch (number % 4)
            {
                case 0:
                    await InsertAsync(child, (seed * 100) + number);
                    break;
                case 1:
                    await child.Set<PieceSchema.Piece>().DeleteAsync((long)((seed * 100) + number - 1));
                    break;
                case 2:
                    await using (await child.Locks.AcquireExclusiveAsync("one for all"))
                    {
                        await Task.Delay(3);
                    }

                    break;
                default:
                    await child.WaitForPositionAsync(Ahead(child.Position, 1_000_000), ReplicationNodes.BeyondTheBound);
                    break;
            }
        }
        catch (Exception exception) when (exception is LatticeException or ObjectDisposedException or OperationCanceledException)
        {
            // The child lost its master, or closed.
        }
    }

    private static (int Claims, long Bytes) Claims(EngineDatabase master)
    {
        var claims = (-1, -1L);
        _ = master.TryRunMaintenanceStep(parts => claims = (parts.Delivery.CursorCount, parts.Delivery.PendingBytes));
        return claims;
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
