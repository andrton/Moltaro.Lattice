using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// A link between one child and its master whose network goes away in one direction or in both and comes back: a severed
// direction passes nothing, the end of a connection included, so that neither side learns of the other. Once healed it
// passes first what it holds. A severed direction reads one more chunk of its sender and leaves the rest in the system.
internal sealed class SeveredLink : IAsyncDisposable
{
    private readonly LoopbackLink _link;
    private volatile Cut? _toMaster;
    private volatile Cut? _toChild;
    private int _sentBytes;

    private SeveredLink(Uri master)
    {
        _link = new LoopbackLink(master, CopyToChildAsync, CopyToMasterAsync);
    }

    public Uri Address => _link.Address;

    // Bytes the child has sent and the link has read, the held ones included.
    public int SentBytes => Volatile.Read(ref _sentBytes);

    public static SeveredLink Start(Uri master) => new(master);

    // From now on, or once so many more bytes have passed.
    public void SeverToMaster(int after = 0) => _toMaster = new Cut(after);

    public void SeverToChild() => _toChild = new Cut(0);

    public void Sever()
    {
        SeverToMaster();
        SeverToChild();
    }

    public void HealToMaster() => _toMaster?.Healed.TrySetResult();

    public void HealToChild() => _toChild?.Healed.TrySetResult();

    public ValueTask DisposeAsync() => _link.DisposeAsync();

    private Task CopyToMasterAsync(Socket child, Socket master, CancellationToken cancellationToken) =>
        CopyAsync(child, master, () => _toMaster, read => Interlocked.Add(ref _sentBytes, read), cancellationToken);

    private Task CopyToChildAsync(Socket master, Socket child, CancellationToken cancellationToken) =>
        CopyAsync(master, child, () => _toChild, _ => { }, cancellationToken);

    private static async Task CopyAsync(Socket from, Socket to, Func<Cut?> severed, Action<int> count, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = 0;
            SocketException? reset = null;
            try
            {
                read = await from.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
            }
            catch (SocketException exception)
            {
                // It reaches the other side once the direction passes again.
                reset = exception;
            }

            count(read);
            var passed = 0;
            if (severed() is { } cut)
            {
                passed = Math.Min(read, cut.Left);
                cut.Left -= passed;
                await LoopbackLink.SendAsync(to, buffer.AsMemory(0, passed), cancellationToken);
                if (passed < read || read == 0)
                {
                    await cut.Healed.Task.WaitAsync(cancellationToken);
                }
            }

            if (reset is not null)
            {
                throw reset;
            }

            if (read == 0)
            {
                return;
            }

            await LoopbackLink.SendAsync(to, buffer.AsMemory(passed, read - passed), cancellationToken);
        }
    }

    // Left is used by the copy of its direction alone.
    private sealed class Cut(int left)
    {
        public int Left { get; set; } = left;

        public TaskCompletionSource Healed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
