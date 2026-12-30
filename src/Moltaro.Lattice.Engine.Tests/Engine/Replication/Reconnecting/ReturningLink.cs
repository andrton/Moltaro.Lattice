using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;
using static Moltaro.Lattice.TestSupport.Replication.ConnectionEnds;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A loopback link between one child and its master over which the child can come back, where LoopbackLink passes one
// connection. Each connection it accepts is an attempt of the child. It is reset at once while the link refuses, and
// otherwise passed to the master the link leads to then (LinkPass), frame by frame, through the functions a test gives.
// The link listens until it ends, so the test sees every attempt.
internal sealed class ReturningLink : IAsyncDisposable
{
    // Guards the passes, the runs and the master, which the accepting task and the test reach.
    private readonly Lock _lock = new();

    private readonly List<LinkPass> _passes = [];

    private readonly List<Task> _runs = [];

    private readonly CancellationTokenSource _ended = new();

    private readonly TcpListener _listener;

    private readonly Task _accepting;

    private IPEndPoint _master;

    private int _attempts;

    private bool _refusing;

    private ReturningLink(Uri masterUri)
    {
        _master = EndPointOf(masterUri);
        _listener = new TcpListener(LoopbackAddresses.Next(), 0);
        _listener.Server.ReceiveBufferSize = LoopbackLink.ReceiveBuffer;
        SystemPort.Ask(_listener.Start);
        Address = new Uri($"lattice://{_listener.LocalEndpoint}");
        _accepting = AcceptAsync();
    }

    // The address the child is given.
    public Uri Address { get; }

    // Every connection accepted so far, those it reset at once included.
    public int Attempts => Volatile.Read(ref _attempts);

    // While it is set, each connection is reset as soon as it is accepted, as by a master that is not there.
    public bool Refusing
    {
        get => Volatile.Read(ref _refusing);
        set => Volatile.Write(ref _refusing, value);
    }

    // Called on the accepting task with the number of each attempt, from 1, before it is passed or reset.
    public Action<int>? Accepted { get; set; }

    // The frame to pass in the place of each one of the child, or of the master: the frame itself, another, or null to
    // drop it. The stream stands while the task has not ended, until the pass ends: the link then reads nothing more from
    // that side, and a test does not learn that the side has ended. A test that waits for that end drops the frame.
    public Func<LinkPass, WireFrame, ValueTask<WireFrame?>>? FromChild { get; set; }

    public Func<LinkPass, WireFrame, ValueTask<WireFrame?>>? FromMaster { get; set; }

    // The connections that reached a master, in their order.
    public IReadOnlyList<LinkPass> Passes
    {
        get
        {
            lock (_lock)
            {
                return [.. _passes];
            }
        }
    }

    public static ReturningLink Start(Uri masterUri) => new(masterUri);

    // The connections accepted from now on go to this master.
    public void LeadTo(Uri masterUri)
    {
        lock (_lock)
        {
            _master = EndPointOf(masterUri);
        }
    }

    // Waits until the child has made so many attempts.
    public Task AttemptAsync(int number) =>
        Eventually.HoldsAsync(() => Attempts >= number, () => $"The child made {Attempts} attempts to reach its master, not {number}.");

    // Waits for the connection of the number given, from 1, that reached a master.
    public async Task<LinkPass> PassAsync(int number)
    {
        await Eventually.HoldsAsync(() => Passes.Count >= number,
            () => $"The child connected {Passes.Count} times, not {number}: it did not come back to its master by itself.");
        return Passes[number - 1];
    }

    // The network between the child and its master fails, and stays away while the link refuses.
    public void Cut(bool refusing = false)
    {
        Refusing = refusing;
        Passes[^1].Cut();
    }

    public async ValueTask DisposeAsync()
    {
        await _ended.CancelAsync();
        _listener.Stop();
        foreach (var pass in Passes)
        {
            pass.Cut();
        }

        await BoundedWait.ForAsync(_accepting, "The end of the link");
        Task[] runs;
        lock (_lock)
        {
            runs = [.. _runs];
        }

        await BoundedWait.ForAsync(Task.WhenAll(runs), "The end of the connections of the link");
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
                // The link ended, or an attempt ended before it was accepted.
                continue;
            }

            var number = Interlocked.Increment(ref _attempts);
            Accepted?.Invoke(number);
            if (Refusing)
            {
                Reset(child);
                continue;
            }

            await PassAsync(child);
        }
    }

    private async Task PassAsync(Socket child)
    {
        IPEndPoint endPoint;
        lock (_lock)
        {
            endPoint = _master;
        }

        var master = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = LoopbackLink.ReceiveBuffer };
        try
        {
            await SystemPort.AskAsync(() => master.ConnectAsync(endPoint, _ended.Token).AsTask());
        }
        catch (Exception exception) when (EndsAConnection(exception))
        {
            Reset(master);
            Reset(child);
            return;
        }

        lock (_lock)
        {
            var pass = new LinkPass(this, _passes.Count + 1, child, master);
            _passes.Add(pass);
            _runs.Add(pass.RunAsync());
        }
    }

    private static IPEndPoint EndPointOf(Uri address) => new(IPAddress.Parse(address.Host), address.Port);
}
