using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Children;

// The sockets a master listens with: one at each address its host names and its machine has, all at one port, or none
// at all, so that a master that is Ready can be reached at every one (docs/design/milestone-1-engine-contract.md, "The
// listener of a master").
internal static class ListenSockets
{
    // How often the system chooses for port 0. The port it chooses is free at one address and seldom taken at another.
    private const int PortChoices = 10;

    // InvalidConfiguration, with the address and the reason of the system, when the master cannot listen at one of the
    // addresses; nothing is left open then. The hook of the tests is EngineTestInputs.AfterFirstListenAddress.
    public static Socket[] Open(Uri listenUri, IPAddress[] addresses, Action<int>? afterFirst)
    {
        for (var choice = 1; ; choice++)
        {
            try
            {
                return OpenAll(listenUri, addresses, afterFirst);
            }
            catch (LatticeException exception) when (listenUri.Port == 0 && choice < PortChoices &&
                exception.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
            {
                // Another program has the port the system chose at one of the addresses, which Windows can report as
                // AccessDenied: the system chooses again.
            }
        }
    }

    public static void Close(IEnumerable<Socket> sockets)
    {
        foreach (var socket in sockets)
        {
            socket.Dispose();
        }
    }

    private static Socket[] OpenAll(Uri listenUri, IPAddress[] addresses, Action<int>? afterFirst)
    {
        var sockets = new List<Socket>(addresses.Length);

        try
        {
            BindAll(listenUri, addresses, sockets, afterFirst);

            foreach (var socket in sockets)
            {
                Listen(listenUri, socket);
            }

            return [.. sockets];
        }
        catch
        {
            Close(sockets);
            throw;
        }
    }

    // Adds a socket for each address this machine has, at the port the first one is bound to, and fails without any.
    private static void BindAll(Uri listenUri, IPAddress[] addresses, List<Socket> sockets, Action<int>? afterFirst)
    {
        var port = listenUri.Port;
        LatticeException? absent = null;

        foreach (var address in addresses)
        {
            try
            {
                sockets.Add(Bind(address, port));
            }
            catch (SocketException exception)
            {
                var failure = Failure(listenUri, address, exception);

                if (exception.SocketErrorCode != SocketError.AddressNotAvailable)
                {
                    throw failure;
                }

                // This machine does not have the address, so no child could reach the master there.
                absent ??= failure;
                continue;
            }

            if (sockets.Count == 1 && addresses.Length > 1)
            {
                port = LocalEndPoint(sockets[0]).Port;
                afterFirst?.Invoke(port);
            }
        }

        if (sockets.Count == 0)
        {
            throw absent!;
        }
    }

    private static Socket Bind(IPAddress address, int port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

        try
        {
            // Windows alone would otherwise let a wildcard share the port with a program that has it at one address, and
            // the children that connect there would reach that program.
            socket.ExclusiveAddressUse = true;

            if (address.Equals(IPAddress.IPv6Any))
            {
                // [::] is every address of both families; without this it takes IPv6 alone.
                socket.DualMode = true;
            }

            try
            {
                socket.Bind(new IPEndPoint(address, port));
            }
            catch (SocketException failure) when (port == 0 && RefusedPort.OfBind(failure))
            {
                socket.Bind(new IPEndPoint(address, port));
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // On Linux two sockets can bind one port while neither listens; the one that listens second is refused here.
    private static void Listen(Uri listenUri, Socket socket)
    {
        try
        {
            socket.Listen();
        }
        catch (SocketException exception)
        {
            throw Failure(listenUri, LocalEndPoint(socket).Address, exception);
        }
    }

    private static IPEndPoint LocalEndPoint(Socket socket) => (IPEndPoint)socket.LocalEndPoint!;

    private static LatticeException Failure(Uri listenUri, IPAddress address, SocketException exception) =>
        new(LatticeErrorEnum.InvalidConfiguration, $"The master of {listenUri} cannot listen at {address}: {exception.Message}", exception);
}
