using System.Net;

namespace Moltaro.Lattice.TestSupport.Replication;

// An address of its own for every socket of a test that listens, at a port the system chooses. A port of 127.0.0.1 that a
// test has freed is soon given to another one, and whoever still dials it then reaches a stranger; at an address nobody
// else has or had, it finds nobody. The other side dials the whole address, never 127.0.0.1 with the port. Every address
// of 127.0.0.0/8 has to be local, as on Windows and Linux; macOS configures 127.0.0.1 alone.
internal static class LoopbackAddresses
{
    // Static because all tests of a process share its block (LoopbackBlock), which it holds until it ends.
    private static readonly LoopbackBlock OfThisProcess = LoopbackBlock.Claim();

    // An address given to nobody before.
    public static IPAddress Next() => OfThisProcess.Next();

    // The ListenUri of a master at the next address. The open master reports the port in its own ListenUri, and that is
    // the address its children are given.
    public static Uri NextListenUri() => new($"lattice://{Next()}:0");
}
