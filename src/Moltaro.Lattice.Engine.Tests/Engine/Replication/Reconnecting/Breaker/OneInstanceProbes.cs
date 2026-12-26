using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a claim belongs to the instance that left it, which has at most one", and against a return that finds the
// older connection of its instance standing, being ended, or coming at the same moment (docs/design/milestone-1-engine-contract.md,
// "The claims of lost children"). The children are made by hand. A seed gives what each does; the threads decide which of two
// connections the master hears first.
public sealed class OneInstanceProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Instances = Number("LATTICE_BREAKER_INSTANCES", 12);

    private static readonly int Returns = Number("LATTICE_BREAKER_ROUNDS", 40);

    private static readonly int Seed = Number("LATTICE_BREAKER_SEED", 1);

    [Fact]
    public async Task An_instance_that_comes_back_in_any_way_is_never_refused_stands_over_one_connection_and_leaves_one_claim()
    {
        await using var master = await DeliveryMaster.OpenAsync(timeout: ReplicationNodes.BeyondTheBound);
        await InsertAsync(master, 1);
        var handshake = await Handshake.RecordSettledAsync(master);

        // Each has a place before the first write after it.
        var instances = Enumerable.Range(0, Instances).Select(number => new Instance(master, handshake, new Random(HashCode.Combine(Seed, number)))).ToList();
        foreach (var instance in instances)
        {
            await instance.StartAsync();
        }

        using var stop = new CancellationTokenSource();
        var writing = WriteAsync(master, stop.Token);
        await Task.WhenAll(instances.Select(instance => Task.Run(instance.RunAsync)));
        await stop.CancelAsync();
        var writes = await writing;
        output.WriteLine($"Seed {Seed}: {Instances} instances came back {Returns} times each over {writes} writes, {instances.Sum(instance => instance.Twice)} times twice at once.");

        // All are back, and then all have left.
        await MasterServesAsync(master, Instances);
        Assert.Equal((Instances, 0), await KeptAsync(master));
        instances.ForEach(instance => instance.Leave());
        await MasterServesAsync(master, 0);
        Assert.Equal((Instances, Instances), await KeptAsync(master));
        await Task.WhenAll(instances.Select(instance => instance.StartAsync()));
        instances.ForEach(instance => instance.Leave());
        await MasterServesAsync(master, 0);
        Assert.Equal((Instances, Instances), await KeptAsync(master));
    }

    // One write after another until it is stopped: how many.
    private static async Task<int> WriteAsync(EngineDatabase master, CancellationToken stop)
    {
        var key = 10;
        while (!stop.IsCancellationRequested)
        {
            await InsertAsync(master, key++);
            await Task.Delay(1, CancellationToken.None);
        }

        return key - 10;
    }

    // The step does not wait for the lock of the writes, which the end of a connection may still hold.
    private static async Task<(int Places, int Claims)> KeptAsync(EngineDatabase master)
    {
        var kept = (-1, -1);
        await Eventually.HoldsAsync(() => master.TryRunMaintenanceStep(parts => kept = (parts.Delivery.CursorCount, parts.Delivery.ClaimCount)),
            "The places of the children could not be counted.");
        return kept;
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;

    // A child: its number, the connection it follows, and what it has applied, which never goes back.
    private sealed class Instance(EngineDatabase master, Handshake handshake, Random random)
    {
        private readonly Lock _lock = new();

        private readonly HelloBody _hello = handshake.Child with
        {
            Instance = Guid.NewGuid(),
            DatabaseId = handshake.Master.DatabaseId,
            History = handshake.Master.History,
            SchemaFingerprint = handshake.Master.SchemaFingerprint,
            Leadership = master.Position.Leadership,
        };

        private ulong _applied = master.Position.Sequence;

        private Peer _standing = null!;

        public int Twice { get; private set; }

        public async Task StartAsync()
        {
            (_standing, _) = await ConnectAsync();
            Assert.True(await IsAcceptedAsync(_standing));
        }

        public async Task RunAsync()
        {
            for (var round = 0; round < Returns; round++)
            {
                var old = _standing;
                var ending = Task.CompletedTask;
                var how = random.Next(3);
                if (how == 0)
                {
                    old.Reset();
                }
                else if (how == 1)
                {
                    var spin = random.Next(100_000);
                    ending = Task.Run(() =>
                    {
                        Thread.SpinWait(spin);
                        old.Reset();
                    });
                }

                _standing = random.Next(3) == 0
                    ? await ComeTwiceAsync()
                    : await FollowAsync(await ConnectAsync(), random.Next(1, 4), confirms: true) ?? throw new InvalidOperationException($"The connection of the return {round} did not stand.");
                await ending;
                if (how == 2)
                {
                    Assert.False(await StandsAsync(old, master.Position.Sequence), "The older connection stands beside the new one.");
                    old.Dispose();
                }
            }
        }

        public void Leave() => _standing.Reset();

        // Neither confirms anything, since the other one said the same position. The master ends the older of them.
        private async Task<Peer> ComeTwiceAsync()
        {
            Twice++;
            var both = await Task.WhenAll(Task.Run(ConnectAsync), Task.Run(ConnectAsync));
            var followed = await Task.WhenAll(both.Select(came => FollowAsync(came, 1, confirms: false)));
            var after = master.Position.Sequence;
            Peer? stands = null;
            foreach (var peer in followed.OfType<Peer>())
            {
                if (await StandsAsync(peer, after))
                {
                    Assert.True(stands is null, "Two connections of one instance stand.");
                    stands = peer;
                }
                else
                {
                    peer.Dispose();
                }
            }

            return stands ?? throw new InvalidOperationException("Neither of two connections that came at once stands.");
        }

        // The connection, and the position it said.
        private async Task<(Peer Peer, ulong From)> ConnectAsync()
        {
            var peer = await Peer.ConnectAsync(master.ListenUri!);
            ulong applied;
            lock (_lock)
            {
                applied = _applied;
            }

            await peer.SendAsync(handshake.HelloWith(_hello with { Sequence = applied }));
            return (peer, applied);
        }

        // False when the master ended it without an answer, as it does with one that is out of date.
        private static async Task<bool> IsAcceptedAsync(Peer peer)
        {
            var (frames, ended) = await peer.ReceiveUntilOrTheEndAsync(frame => frame.Kind is FrameKindEnum.LoadEnd or FrameKindEnum.Refuse);
            Assert.True(ended || frames[^1].Kind == FrameKindEnum.LoadEnd, "The master refused an instance whose claim it has to hold.");
            return !ended;
        }

        // The master sends it a change published after the sequence.
        private static async Task<bool> StandsAsync(Peer peer, ulong after)
        {
            var (_, ended) = await peer.ReceiveUntilOrTheEndAsync(frame => frame.Kind == FrameKindEnum.Transaction && TransactionPayload.SequenceOf(frame) > after);
            return !ended;
        }

        // Applies so many changes and confirms all or all but the last: null once the master ended the connection.
        private async Task<Peer?> FollowAsync((Peer Peer, ulong From) came, int changes, bool confirms)
        {
            var (peer, last) = came;
            if (!await IsAcceptedAsync(peer))
            {
                peer.Dispose();
                return null;
            }

            for (var change = 0; change < changes; change++)
            {
                var (frames, ended) = await peer.ReceiveUntilOrTheEndAsync(frame => frame.Kind == FrameKindEnum.Transaction);
                if (ended)
                {
                    peer.Dispose();
                    return null;
                }

                var sequence = TransactionPayload.SequenceOf(frames[^1]);
                Assert.True(sequence == last + 1, $"The change {sequence} came to an instance at {last}.");
                last = sequence;
                lock (_lock)
                {
                    _applied = Math.Max(_applied, sequence);
                }
            }

            if (confirms)
            {
                await peer.SendAppliedAsync(last - (ulong)random.Next(2));
            }

            return peer;
        }
    }
}
