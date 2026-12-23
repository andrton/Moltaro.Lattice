using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// The waits of a master for the Hello of each node that connects to it, on a clock of delivery that only the test
// moves: the master is given Time as its EngineTestInputs.DeliveryTime and ObserveRead as its BeforeHelloRead. The wait
// for a peer that ConnectAsync returned has begun, so the clock moves within it from then on.
internal sealed class HelloWaits
{
    private int _reads;

    public ControlledTime Time { get; } = new();

    public void ObserveRead() => Interlocked.Increment(ref _reads);

    public Task<Peer> ConnectAsync(EngineDatabase master) => ConnectAsync(master.ListenUri!);

    // At one of the addresses the master listens at.
    public async Task<Peer> ConnectAsync(Uri address)
    {
        var before = Volatile.Read(ref _reads);
        var peer = await Peer.ConnectAsync(address);
        await ReadsAsync(before + 1);
        return peer;
    }

    // Connects peers that send nothing, a bounded number at a time, into the array given: it holds those that
    // connected also when this fails.
    public async Task ConnectAsync(EngineDatabase master, Peer[] peers)
    {
        var before = Volatile.Read(ref _reads);
        await Parallel.ForAsync(0, peers.Length, new ParallelOptions { MaxDegreeOfParallelism = 16 },
            async (index, _) => peers[index] = await Peer.ConnectAsync(master.ListenUri!));
        await ReadsAsync(before + peers.Length);
    }

    // Sends the bytes, which do not complete a frame, and completes once the master has read them and reads again.
    public async Task SendPartAsync(Peer peer, ReadOnlyMemory<byte> part)
    {
        var before = Volatile.Read(ref _reads);
        await peer.SendBytesAsync(part, completedFrames: 0);
        await ReadsAsync(before + 1);
    }

    // Delivers what is due, with the clock standing still, until the master has ended the connection, and fails
    // when it does not within the bound; returns the frames the peer received.
    public async Task<IReadOnlyList<WireFrame>> EndAsync(Peer peer)
    {
        const string Failure = "The master did not end the connection at the deadline of its Hello.";
        var ending = peer.ReceiveUntilTheEndAsync();

        await Eventually.HoldsAsync(() =>
        {
            Time.DeliverDueTimers();
            return ending.IsCompleted;
        }, Failure);

        try
        {
            return await ending;
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException(Failure, exception);
        }
    }

    private Task ReadsAsync(int count) =>
        Eventually.HoldsAsync(() => Volatile.Read(ref _reads) >= count,
            () => $"The master began {Volatile.Read(ref _reads)} reads for a Hello, where the test waits for {count}, within {Bound}.");
}
