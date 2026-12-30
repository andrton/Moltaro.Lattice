using System.Net;
using System.Net.Sockets;

namespace Moltaro.Lattice.TestSupport.Replication;

// The 65,023 addresses of one 127.n.0.0/16 for one process, claimed by listening at its first address, at a port every
// process of the tests knows, for as long as the process runs: the system lets one socket listen there, so two processes
// that run at a time never share a block. The block of a process that has ended can be claimed again: what dialed its
// addresses ended with it.
internal sealed class LoopbackBlock : IDisposable
{
    // Below the ranges from which Linux and Windows give a port to whoever asks for any.
    private const int ClaimPort = 19_127;

    // The last number of an address goes from 1 to 254: some systems do not take 0 and 255 for a host.
    private const int Hosts = 254;

    private readonly TcpListener _claim;

    private readonly byte _number;

    private int _given;

    private LoopbackBlock(TcpListener claim, byte number)
    {
        _claim = claim;
        _number = number;
    }

    // 127.0.0.0/16 is left out: the system and other programs listen there.
    public static LoopbackBlock Claim()
    {
        for (byte number = 1; number < byte.MaxValue; number++)
        {
            var claim = new TcpListener(AddressOf(number, 0), ClaimPort);
            try
            {
                claim.Start();
                return new LoopbackBlock(claim, number);
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                claim.Dispose();
            }
        }

        throw new InvalidOperationException($"Every block of loopback addresses is claimed: something listens at port {ClaimPort} in each of them.");
    }

    // The next address of the block. The first one is the claim.
    public IPAddress Next()
    {
        var index = Interlocked.Increment(ref _given);

        return index < 256 * Hosts
            ? AddressOf(_number, index)
            : throw new InvalidOperationException($"This process has used every address of 127.{_number}.0.0/16.");
    }

    public void Dispose() => _claim.Dispose();

    private static IPAddress AddressOf(byte number, int index) => new([127, number, (byte)(index / Hosts), (byte)(index % Hosts + 1)]);
}
