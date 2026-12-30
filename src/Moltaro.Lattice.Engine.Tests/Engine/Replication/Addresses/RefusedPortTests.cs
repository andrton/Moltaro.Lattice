using System.Net;
using Moltaro.Lattice.Engine.Child;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Addresses;

// Windows refuses the one call that meets the end of its ports (EndOfPorts), and no shortage is behind it: a master that
// lets the system choose its port listens all the same, and a child reaches its master in the same attempt.
public sealed class RefusedPortTests
{
    [Fact]
    public async Task A_master_at_port_0_listens_also_when_the_system_refuses_a_port_once()
    {
        using var end = EndOfPorts.Hold();
        var address = LoopbackAddresses.Next();
        var listenUri = new Uri($"lattice://{address}:0");

        await end.PassAsync(() =>
        {
            var sockets = ListenSockets.Open(listenUri, [address], afterFirst: null);
            var port = ((IPEndPoint)sockets[0].LocalEndPoint!).Port;
            ListenSockets.Close(sockets);
            return Task.FromResult(port);
        });
    }

    // One attempt, on a clock that stands still, as many tests have it: there the pause before a second one never ends.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_reaches_its_master_in_one_attempt_also_when_the_system_refuses_a_port_once(bool byName)
    {
        using var end = EndOfPorts.Hold();
        var address = byName ? (await Dns.GetHostAddressesAsync("localhost"))[0] : LoopbackAddresses.Next();
        await using var listener = new EndingListener(address);
        var masterUri = new Uri($"lattice://{(byName ? "localhost" : address)}:{listener.EndPoint.Port}");
        var connector = new MasterConnector(ReplicationNodes.ChildOptions(masterUri), new MemoryBudget(), new EngineTestInputs { Time = new StillTime() });
        var hello = HelloCheck.Of(Guid.Empty, 0, default, LatticeRoleEnum.Child, 1_000, TestOptions.DatabaseName, LeadershipLine.Empty);

        await end.PassAsync(listener, () => Assert.ThrowsAnyAsync<Exception>(() => connector.ReturnAsync(hello, CancellationToken.None)));
    }
}
