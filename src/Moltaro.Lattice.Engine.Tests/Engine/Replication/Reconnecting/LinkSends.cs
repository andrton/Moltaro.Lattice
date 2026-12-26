using System.Net.Sockets;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// What a LinkPass sends to one side, one send at a time. Linux tells of a reset once: when a send to a side met it, the copy
// from that side reads the end of the stream, as from a side that ended in order, and has to ask here before it passes that on.
// Windows tells both, and tells a send that waits of a reset after an end in order too.
internal sealed class LinkSends
{
    private readonly SemaphoreSlim _one = new(1);

    private bool _metAReset;

    public async Task SendAsync(Socket to, ReadOnlyMemory<byte> bytes, CancellationToken over)
    {
        await _one.WaitAsync(over);
        try
        {
            await LoopbackLink.SendAsync(to, bytes, over);
        }
        catch (SocketException exception) when (!OperatingSystem.IsWindows() && exception.SocketErrorCode == SocketError.ConnectionReset)
        {
            _metAReset = true;
            throw;
        }
        finally
        {
            _one.Release();
        }
    }

    // Once no send is under way.
    public async Task<bool> MetAResetAsync(CancellationToken over)
    {
        await _one.WaitAsync(over);
        try
        {
            return _metAReset;
        }
        finally
        {
            _one.Release();
        }
    }
}
