using System.Net;
using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a connection before its stream ends at once" at the close of the master
// (docs/design/milestone-1-engine-contract.md, "A connection on the master"): a child that comes back meanwhile does not
// wait for an answer until its OpenTimeout. The moment is drawn, so a run can pass by chance.
public sealed class ConnectionsAtACloseProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Rounds = Number("LATTICE_BREAKER_ROUNDS", 15);

    private static readonly int Seed = Number("LATTICE_BREAKER_SEED", 1);

    private static readonly TimeSpan Heard = TimeSpan.FromSeconds(3);

    // A connection that was not made by then was refused, which the system may try again for seconds.
    private static readonly TimeSpan Refused = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task A_peer_that_connects_while_the_master_closes_hears_that_its_connection_ended()
    {
        var (connected, silent) = (0, 0);
        for (var round = 0; round < Rounds; round++)
        {
            var random = new Random(Seed + round);
            await using var master = await DeliveryMaster.OpenAsync();
            var address = new IPEndPoint(IPAddress.Loopback, master.ListenUri!.Port);
            var peers = Enumerable.Range(0, 8).Select(_ =>
            {
                var spin = random.Next(200_000);
                return Task.Run(() => TellAsync(address, spin));
            }).ToList();
            Thread.SpinWait(random.Next(200_000));
            await master.DisposeAsync().AsTask().WaitAsync(Bound);
            foreach (var heard in await Task.WhenAll(peers).WaitAsync(Bound))
            {
                connected += heard is null ? 0 : 1;
                silent += heard == false ? 1 : 0;
            }
        }

        output.WriteLine($"Seed {Seed}: {Rounds} closes, {connected} peers connected, {silent} heard nothing for {Heard}.");
        Assert.Equal(0, silent);
    }

    // Null when it did not connect, false when it heard nothing.
    private static async Task<bool?> TellAsync(IPEndPoint address, int spin)
    {
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Thread.SpinWait(spin);
        try
        {
            using var closed = new CancellationTokenSource(Refused);
            await peer.ConnectAsync(address, closed.Token);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return null;
        }

        try
        {
            using var patience = new CancellationTokenSource(Heard);
            await peer.ReceiveAsync(new byte[1].AsMemory(), SocketFlags.None, patience.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
