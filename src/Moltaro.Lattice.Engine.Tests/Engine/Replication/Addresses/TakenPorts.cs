using System.Net;
using System.Net.Sockets;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Addresses;

// Takes the ports the system chooses for a master at port 0 away from it: the master is given OnChoice as its
// EngineTestInputs.AfterFirstListenAddress, and the first choices, the given number of them, are listened at here, at
// another address of its name, before it gets there. The master opens or fails before the test reads Choices.
internal sealed class TakenPorts(IPAddress address, int count) : IDisposable
{
    private readonly Dictionary<int, TcpListener> _listeners = [];

    // Every port the system chose, in order; one it chose again is there again.
    public List<int> Choices { get; } = [];

    public void OnChoice(int port)
    {
        Choices.Add(port);

        if (Choices.Count <= count)
        {
            Take(port);
        }
        else
        {
            Leave(port);
        }
    }

    public void Dispose()
    {
        foreach (var listener in _listeners.Values)
        {
            listener.Dispose();
        }
    }

    // The system may choose a port again that was taken at an earlier choice: it is taken already, and stays so.
    private void Take(int port)
    {
        if (_listeners.ContainsKey(port))
        {
            return;
        }

        var listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        listener.Start();
        _listeners.Add(port, listener);
    }

    // This choice has to succeed, so a port taken at an earlier choice is given back.
    private void Leave(int port)
    {
        if (_listeners.Remove(port, out var listener))
        {
            listener.Dispose();
        }
    }
}
