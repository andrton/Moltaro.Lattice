using System.Net;
using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;
using static Moltaro.Lattice.TestSupport.Replication.ConnectionEnds;

namespace Moltaro.Lattice.TestSupport.Replication;

// A link between one child and its master whose connections fail at any byte, as the random numbers say, while it fails:
// a frame can be cut in the middle, in either direction, and what was sent and not read is lost. The master's side of
// some of them stands after the child has lost its own, and is heard no more. No end is in order.
internal sealed class FailingLink : IAsyncDisposable
{
    private readonly Random _random;

    private readonly Lock _lock = new();

    private readonly HashSet<Socket> _sockets = [];

    private readonly List<Task> _runs = [];

    private readonly CancellationTokenSource _ended = new();

    private readonly TcpListener _listener;

    private readonly Task _accepting;

    private readonly TimeSpan _longest;

    private readonly bool _damages;

    private Uri _master;

    private volatile bool _failing;

    private volatile CancellationTokenSource _current = new();

    private int _connections;

    private FailingLink(Uri master, int seed, TimeSpan longest, bool damages)
    {
        _master = master;
        _random = new Random(seed);
        _longest = longest;
        _damages = damages;
        _listener = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(_listener.Start);
        Address = new Uri($"lattice://{_listener.LocalEndpoint}");
        _accepting = AcceptAsync();
    }

    private enum FailureEnum
    {
        // Both sides, once so many bytes have passed to one of them, or once its time is up.
        Both,

        // The child alone; the side of the master stands until the link ends or the master ends it.
        ChildAlone,

        // Nothing passes to the master any more for a while, then both.
        SilentToMaster,

        // Nothing passes to the child any more for a while, then both.
        SilentToChild,

        // The connection is reset as soon as it is accepted.
        AtOnce,
    }

    public Uri Address { get; }

    // The connections accepted.
    public int Connections => Volatile.Read(ref _connections);

    // With damages, the failure of some connections is one wrong byte, and the connection ends once its time is up.
    public static FailingLink Start(Uri master, int seed, TimeSpan? longest = null, bool damages = false) =>
        new(master, seed, longest ?? TimeSpan.FromMilliseconds(120), damages);

    // The connections accepted from now on go to this master.
    public void LeadTo(Uri master) => Volatile.Write(ref _master, master);

    // From now on connections fail; the one that stands does at once.
    public void Fail()
    {
        _failing = true;
        _current.Cancel();
    }

    // From now on no new connection fails; the one that stands may.
    public void Mend() => _failing = false;

    public async ValueTask DisposeAsync()
    {
        await _ended.CancelAsync();
        _listener.Stop();
        await _accepting.WaitAsync(Bound);
        await _current.CancelAsync();
        Socket[] sockets;
        Task[] runs;
        lock (_lock)
        {
            sockets = [.. _sockets];
            runs = [.. _runs];
        }

        foreach (var socket in sockets)
        {
            Reset(socket);
        }

        await Task.WhenAll(runs).WaitAsync(Bound);
    }

    private async Task AcceptAsync()
    {
        while (!_ended.IsCancellationRequested)
        {
            Socket child;
            try
            {
                child = await _listener.AcceptSocketAsync(_ended.Token);
            }
            catch (Exception exception) when (_ended.IsCancellationRequested || EndsAConnection(exception))
            {
                continue;
            }

            Interlocked.Increment(ref _connections);
            var current = new CancellationTokenSource();
            _current = current;
            var failure = _failing ? Next() : null;
            lock (_lock)
            {
                _runs.RemoveAll(run => run.IsCompletedSuccessfully);
                _runs.Add(Task.Run(() => RunAsync(child, failure, current.Token)));
            }
        }
    }

    // How a connection fails. The accepting task alone draws the numbers.
    private Failure Next()
    {
        var kind = (FailureEnum)_random.Next(5);

        // The handshake takes a few hundred bytes, a small transaction or a request about as many.
        var bytes = _random.Next(4) switch
        {
            0 => _random.Next(1, 60),
            1 => _random.Next(1, 600),
            2 => _random.Next(1, 6_000),
            _ => _random.Next(1, 200_000),
        };
        var countsToMaster = kind switch
        {
            FailureEnum.SilentToMaster => true,
            FailureEnum.SilentToChild => false,
            _ => _random.Next(2) == 0,
        };
        return new Failure(kind, countsToMaster, bytes, TimeSpan.FromMilliseconds(_random.Next(1, (int)_longest.TotalMilliseconds)),
            TimeSpan.FromMilliseconds(_random.Next(0, 30)), _damages && _random.Next(2) == 0);
    }

    private async Task RunAsync(Socket child, Failure? failure, CancellationToken cut)
    {
        Socket? master = null;
        lock (_lock)
        {
            _sockets.Add(child);
        }

        try
        {
            if (failure?.Kind == FailureEnum.AtOnce)
            {
                return;
            }

            var address = Volatile.Read(ref _master);
            master = await SystemPort.ConnectAsync(new IPEndPoint(IPAddress.Parse(address.Host), address.Port), token: cut);
            lock (_lock)
            {
                _sockets.Add(master);
            }

            // The direction whose bytes are counted ends first; the other goes on until the connection is over.
            using var over = CancellationTokenSource.CreateLinkedTokenSource(cut);
            using var counted = CancellationTokenSource.CreateLinkedTokenSource(over.Token);
            if (failure is not null)
            {
                counted.CancelAfter(failure.Time);
            }

            var countsToMaster = failure?.CountsToMaster ?? true;
            var (from, to) = countsToMaster ? (child, master) : (master, child);
            var first = CopyAsync(from, to, failure?.Bytes ?? long.MaxValue, counted.Token, failure?.Damages ?? false);
            var second = CopyAsync(to, from, long.MaxValue, over.Token);
            var endedInOrder = await await Task.WhenAny(first, second);
            if (endedInOrder)
            {
                await Task.WhenAll(first, second);
                return;
            }

            switch (failure?.Kind)
            {
                case FailureEnum.SilentToMaster or FailureEnum.SilentToChild:
                    await Task.WhenAny(second, Task.Delay(failure.Silence, over.Token));
                    break;
                case FailureEnum.ChildAlone:
                    await over.CancelAsync();
                    Reset(child);
                    await DiscardAsync(master);
                    break;
            }

            await over.CancelAsync();
            await Task.WhenAll(first, second);
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The master is not there, or the link ended.
        }
        finally
        {
            End(child);
            if (master is not null)
            {
                End(master);
            }
        }
    }

    private void End(Socket socket)
    {
        Reset(socket);
        lock (_lock)
        {
            _sockets.Remove(socket);
        }
    }

    // Reads what the master still sends until it ends the connection.
    private async Task DiscardAsync(Socket master)
    {
        var buffer = new byte[4096];
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(_ended.Token);
        patience.CancelAfter(Bound);
        while (await master.ReceiveAsync(buffer, SocketFlags.None, patience.Token) != 0)
        {
        }
    }

    // Copies until so many bytes have passed or the token ends it: false then, and true once the sender has ended its
    // side in order, which is passed on.
    private static async Task<bool> CopyAsync(Socket from, Socket to, long most, CancellationToken over, bool damages = false)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (most > 0)
            {
                var read = await from.ReceiveAsync(buffer.AsMemory(0, (int)Math.Min(most, buffer.Length)), SocketFlags.None, over);
                if (read == 0)
                {
                    to.Shutdown(SocketShutdown.Send);
                    return true;
                }

                if (damages && read == most)
                {
                    // Bytes come after the wrong one, so that the receiver has the whole frame and finds it.
                    buffer[read - 1] ^= 1;
                    damages = false;
                    most = long.MaxValue;
                }

                for (var sent = 0; sent < read;)
                {
                    sent += await to.SendAsync(buffer.AsMemory(sent, read - sent), SocketFlags.None, over);
                }

                most -= read;
            }
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            // The connection is over.
        }

        return false;
    }

    private sealed record Failure(FailureEnum Kind, bool CountsToMaster, long Bytes, TimeSpan Time, TimeSpan Silence, bool Damages);
}
