using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// The numbers of the descriptors a master is told for the sockets it accepts at the first of its two addresses, in the
// order it accepts them, the last one again for every later socket (EngineTestInputs.DescriptorNumber). A socket
// accepted at the second address has a number that is never in a reserve.
internal sealed class DescriptorNumbers(params long[] numbers)
{
    private int _accepted;

    private Socket? _last;

    private volatile bool _previousWasClosed;

    public IPAddress[] Addresses { get; } = [SeparateAddress(), SeparateAddress()];

    // How many sockets the master has accepted at the first address.
    public int Accepted => Volatile.Read(ref _accepted);

    // Whether the socket accepted at the first address before the last one was closed when the last one was accepted.
    public bool PreviousWasClosed => _previousWasClosed;

    // One task of the master accepts at the first address, so nothing here runs twice at a time.
    public long Of(Socket accepted)
    {
        if (!((IPEndPoint)accepted.LocalEndPoint!).Address.Equals(Addresses[0]))
        {
            return 0;
        }

        _previousWasClosed = _last?.SafeHandle.IsClosed ?? false;
        _last = accepted;
        var index = Interlocked.Increment(ref _accepted) - 1;
        return numbers[Math.Min(index, numbers.Length - 1)];
    }

    public Uri AtFirst(EngineDatabase master) => At(Addresses[0], master);

    public Uri AtSecond(EngineDatabase master) => At(Addresses[1], master);

    // A peer that says nothing, at the first address; the master has accepted it and waits for its Hello.
    public Task<Peer> ConnectSilentAsync(HelloWaits waits, EngineDatabase master) => waits.ConnectAsync(AtFirst(master));

    // Completes once the master has accepted the given number of sockets at the first address.
    public Task AcceptedAsync(int count) =>
        Eventually.HoldsAsync(() => Accepted >= count, () => $"The master accepted {Accepted} sockets, where the test waits for {count}.");

    private static Uri At(IPAddress address, EngineDatabase master) => new UriBuilder("lattice", address.ToString(), master.ListenUri!.Port).Uri;

    private static IPAddress SeparateAddress() => IPAddress.Parse(ReplicationNodes.SeparateLoopback().Host);
}
