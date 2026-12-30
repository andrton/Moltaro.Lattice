using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Addresses;

// Whether this machine has ::1, for the tests that need it. Asked by a bind: a Linux system whose kernel has IPv6 off
// still reports Socket.OSSupportsIPv6, and has no such address.
internal static class IPv6Loopback
{
    public const string Missing = "The machine has no ::1.";

    public static bool Exists { get; } = CanBind();

    private static bool CanBind()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            SystemPort.Ask(() => socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0)));
            return true;
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported)
        {
            return false;
        }
    }
}
