using System.Diagnostics;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "what belongs to a connection ends with it, on both nodes", with connections that end at any byte of
// their handshake as well, some of them on the side of the child alone, and with nobody who writes.
public sealed class FlappingChildProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Losses = Number("LATTICE_BREAKER_LOSSES", 100);

    private static readonly int Seed = Number("LATTICE_BREAKER_SEED", 1);

    [Fact]
    public async Task A_child_whose_connections_break_at_any_byte_and_its_master_hold_no_more_after_many_of_them_than_after_a_few()
    {
        await using var master = await DeliveryMaster.OpenAsync(timeout: TimeSpan.FromSeconds(2));
        await InsertAsync(master, 1);
        await using var link = FailingLink.Start(master.ListenUri!, Seed, TimeSpan.FromMilliseconds(10));
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(4)), new EngineTestInputs());

        var few = await LoseAsync(50);
        var many = await LoseAsync(Losses);

        output.WriteLine($"Seed {Seed}: {link.Connections} connections; after 50 losses {few}, and after {Losses} more {many}.");
        Assert.Equal((few.Master, few.Child), (many.Master, many.Child));

        async Task<Held> LoseAsync(int losses)
        {
            link.Fail();
            for (var left = losses; left > 0; left -= 100)
            {
                var until = link.Connections + Math.Min(left, 100);
                await Eventually.HoldsAsync(() => link.Connections >= until, () => $"The child connected {link.Connections} times, not {until}.");
            }

            link.Mend();
            await Eventually.HoldsAsync(() => child.GetLocalStatus() is { Connection: LatticeConnectionStateEnum.Connected, Reason: LatticeStatusReasonEnum.None } && ConnectionProbe.Count(master) == 1 && Kept(master) == (1, 0),
                () => $"The child is {child.GetLocalStatus().Connection}, and the master runs {ConnectionProbe.Count(master)} connections and keeps {Kept(master)} places and bytes.");
            await MasterServesAsync(master, 1);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using var process = Process.GetCurrentProcess();
            return new Held(master.Budget.Charged, child.Budget.Charged, process.HandleCount);
        }
    }

    private static (int Places, long Bytes) Kept(EngineDatabase master)
    {
        var kept = (-1, -1L);
        _ = master.TryRunMaintenanceStep(parts => kept = (parts.Delivery.CursorCount + parts.Delivery.ClaimCount, parts.Delivery.PendingBytes));
        return kept;
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;

    // The charges of both nodes, and the handles of the whole process, which are to be read and not compared.
    private readonly record struct Held(long Master, long Child, int Handles);
}
