using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a connection before its stream ends at once" when the listener of a master stops
// (docs/design/milestone-1-engine-contract.md, "A connection on the master"): a child that comes back meanwhile does not
// wait for an answer until its OpenTimeout, and the close ends. The moment is drawn, so a run can pass by chance.
public sealed class ConnectionsAtACloseProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Rounds = Number("LATTICE_BREAKER_ROUNDS", 6);

    private static readonly int Seed = Number("LATTICE_BREAKER_SEED", 1);

    private static readonly TimeSpan Heard = TimeSpan.FromSeconds(3);

    // A connection that was not made by then was refused, which the system may try again for seconds.
    private static readonly TimeSpan Refused = TimeSpan.FromMilliseconds(300);

    // With every connection in the reserve the master accepts none after the first, whose peer says no Hello: the others wait
    // in the backlog, and the accept waits for the first one.
    [Theory]
    [InlineData("close", false)]
    [InlineData("close", true)]
    [InlineData("fault", false)]
    [InlineData("fault", true)]
    [InlineData("fault and close", false)]
    public async Task A_peer_that_connects_while_the_master_stops_listening_hears_that_its_connection_ended(string stop, bool inReserve)
    {
        var (connected, silent) = (0, 0);
        for (var round = 0; round < Rounds; round++)
        {
            var random = new Random(Seed + round);
            var faulting = false;
            await using var master = await DeliveryMaster.OpenAsync(inputs: new EngineTestInputs
            {
                DescriptorLimit = () => 1_000,
                DescriptorNumber = _ => inReserve ? 999 : 0,
                BeforeRetirement = _ =>
                {
                    if (Volatile.Read(ref faulting))
                    {
                        throw new RetirementInvariantException();
                    }
                },
            });
            await Returning.InsertAsync(master, 1);
            var address = new IPEndPoint(IPAddress.Loopback, master.ListenUri!.Port);
            var peers = Enumerable.Range(0, 8).Select(_ =>
            {
                var spin = random.Next(200_000);
                return Task.Run(() => TellAsync(address, spin));
            }).ToList();
            Thread.SpinWait(random.Next(200_000));

            if (stop != "close")
            {
                Volatile.Write(ref faulting, true);
                var deleting = master.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask();
                if (stop == "fault")
                {
                    await Assert.ThrowsAsync<LatticeException>(() => deleting.WaitAsync(Bound));
                    Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
                }
                else
                {
                    _ = deleting.ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }

            if (stop != "fault")
            {
                await master.DisposeAsync().AsTask().WaitAsync(Bound);
            }

            foreach (var heard in await Task.WhenAll(peers).WaitAsync(Bound))
            {
                connected += heard is null ? 0 : 1;
                silent += heard == false ? 1 : 0;
            }

            await master.DisposeAsync().AsTask().WaitAsync(Bound);
        }

        output.WriteLine($"Seed {Seed}: {Rounds} times a {stop}{(inReserve ? " in the reserve" : "")}, {connected} peers connected, {silent} heard nothing for {Heard}.");
        Assert.Equal(0, silent);
    }

    // Null when it did not connect, false when it heard nothing. It says something at once, as a child says its Hello: Linux
    // can lose a connection between its handshake and a listener that closes, and tells the peer only when it speaks.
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
            await peer.SendAsync(new byte[1].AsMemory(), SocketFlags.None, patience.Token);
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
