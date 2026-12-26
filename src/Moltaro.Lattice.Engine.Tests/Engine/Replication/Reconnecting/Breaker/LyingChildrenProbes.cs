using System.Diagnostics;
using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "no child holds up the writes of its master, whatever it says of itself and however it leaves, and what
// it leaves goes within the limits of a connected child". The peers of the test say that they come back.
public sealed class LyingChildrenProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Peers = Number("LATTICE_BREAKER_PEERS", 100);

    private static readonly int Seed = Number("LATTICE_BREAKER_SEED", 1);

    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(3);

    // Far above what a write takes here.
    private static readonly TimeSpan WriteBound = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Children_that_lie_about_their_position_and_leave_in_every_way_hold_up_no_write_and_leave_nothing()
    {
        await using var master = await DeliveryMaster.OpenAsync(limit: 256 * 1024, timeout: PeerTimeout);
        await InsertAsync(master, 1);
        var handshake = await Handshake.RecordSettledAsync(master);
        var same = Guid.NewGuid();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        using var stop = new CancellationTokenSource();
        var writing = WriteAsync(master, stop.Token);
        var random = new Random(Seed);
        var answers = new SortedDictionary<string, int>();

        for (var asked = 0; asked < Peers;)
        {
            var group = Enumerable.Range(0, 25).Select(_ => new Lie(random.Next(), random.Next(6), random.Next(0, 20))).ToList();
            asked += group.Count;
            foreach (var answer in await Task.WhenAll(group.Select(lie => TellAsync(master, handshake, same, lie))).WaitAsync(2 * Bound))
            {
                answers[answer] = answers.GetValueOrDefault(answer) + 1;
            }
        }

        await stop.CancelAsync();
        var (writes, longest) = await writing;
        output.WriteLine($"Seed {Seed}: {writes} writes, the longest {longest.TotalMilliseconds:0} ms; {string.Join(", ", answers.Select(answer => $"{answer.Value} {answer.Key}"))}.");
        Assert.Contains(answers.Keys, answer => answer.StartsWith(nameof(FrameKindEnum.LoadEnd), StringComparison.Ordinal));
        Assert.True(longest < WriteBound, $"A write of the master took {longest}.");
        await Eventually.AtAsync(child, master.Position);
        Assert.Equal(KeysOf(master), KeysOf(child));
        await MasterServesAsync(master, 1);
        await Eventually.HoldsAsync(() => Kept(master) == (1, 0, 0), () => $"The master keeps {Kept(master)} places, claims and bytes.");
    }

    // All at the position they say, and connected together: each goes on, and the next write reaches each.
    [Fact]
    public async Task Many_children_that_come_back_at_once_all_go_on_and_the_master_writes_meanwhile()
    {
        await using var master = await DeliveryMaster.OpenAsync(timeout: ReplicationNodes.BeyondTheBound);
        for (var key = 1; key <= 7; key++)
        {
            await InsertAsync(master, key);
        }

        var handshake = await Handshake.RecordSettledAsync(master);
        using var stop = new CancellationTokenSource();
        var start = master.Position;

        // It keeps the changes after the position for all of them.
        using var keeper = await Peer.ConnectAsync(master.ListenUri!);
        await keeper.SendAsync(handshake.HelloWith(At(handshake, start)));
        await keeper.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);

        var writing = WriteAsync(master, stop.Token);
        var peers = await Task.WhenAll(Enumerable.Range(0, Peers).Select(async _ =>
        {
            var peer = await Peer.ConnectAsync(master.ListenUri!);
            await peer.SendAsync(handshake.HelloWith(At(handshake, start)));
            return peer;
        })).WaitAsync(2 * Bound);
        try
        {
            await Task.WhenAll(peers.Select(peer => peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd))).WaitAsync(2 * Bound);
            await stop.CancelAsync();
            var (writes, longest) = await writing;
            output.WriteLine($"{Peers} peers, {writes} writes, the longest {longest.TotalMilliseconds:0} ms.");
            var last = await InsertAsync(master, 1_000_000);
            await Task.WhenAll(peers.Select(async peer =>
            {
                var frames = await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction && TransactionPayload.SequenceOf(frame) == last.Position.Sequence);
                var sequences = frames.Where(frame => frame.Kind == FrameKindEnum.Transaction).Select(TransactionPayload.SequenceOf);
                Assert.Equal(Enumerable.Range((int)start.Sequence + 1, (int)(last.Position.Sequence - start.Sequence)).Select(sequence => (ulong)sequence), sequences);
            })).WaitAsync(2 * Bound);
            Assert.True(longest < WriteBound, $"A write of the master took {longest}.");
        }
        finally
        {
            foreach (var peer in peers)
            {
                peer.Dispose();
            }
        }
    }

    private static HelloBody At(Handshake handshake, LatticePosition position) => handshake.Child with
    {
        Instance = Guid.NewGuid(),
        DatabaseId = handshake.Master.DatabaseId,
        History = handshake.Master.History,
        SchemaFingerprint = handshake.Master.SchemaFingerprint,
        Leadership = position.Leadership,
        Sequence = position.Sequence,
    };

    private static HelloBody Say(Random random, Handshake handshake, LatticePosition position, Guid same)
    {
        var hello = At(handshake, position) with
        {
            Sequence = random.Next(9) switch
            {
                0 => 0,
                1 => position.Sequence + 1,
                2 => position.Sequence + 1_000,
                3 => ulong.MaxValue,
                4 => (ulong)random.NextInt64(1, (long)position.Sequence + 1),
                5 => position.Sequence - 1,
                _ => position.Sequence,
            },
        };
        return random.Next(12) switch
        {
            0 => hello with { Leadership = 0 },
            1 => hello with { Leadership = position.Leadership + 1 },
            2 => hello with { Leadership = long.MinValue },
            3 => hello with { History = hello.History + 1 },
            4 or 5 or 6 => hello with { Instance = same },
            7 => hello with { Instance = Guid.Empty },
            _ => hello,
        };
    }

    // No child of this master can hold it. The master writes on meanwhile, but not so much.
    private static bool IsFalse(HelloBody hello, Handshake handshake, LatticePosition position) =>
        hello.History != handshake.Master.History || hello.Leadership != position.Leadership || hello.Sequence >= position.Sequence + 1_000;

    // What the master answered, or how the peer left before it knew.
    private static async Task<string> TellAsync(EngineDatabase master, Handshake handshake, Guid same, Lie lie)
    {
        using var peer = await Peer.ConnectAsync(master.ListenUri!);
        try
        {
            // The master writes on: a position read earlier would be behind.
            var position = master.Position;
            var hello = Say(new Random(lie.Seed), handshake, position, same);
            await peer.SendAsync(handshake.HelloWith(hello));
            switch (lie.End)
            {
                case 0:
                    peer.Reset();
                    return "reset at once";
                case 1:
                    return "closed at once";
            }

            var (frames, ended) = await peer.ReceiveUntilOrTheEndAsync(frame => frame.Kind is FrameKindEnum.LoadEnd or FrameKindEnum.Refuse);
            var answer = ended ? "ended" : frames[^1].Kind.ToString();
            if (answer != nameof(FrameKindEnum.LoadEnd))
            {
                return answer;
            }

            Assert.False(IsFalse(hello, handshake, position),
                $"The master at {position} goes on with a child of the history {hello.History} that says it holds {hello.Leadership}/{hello.Sequence}.");
            await Task.Delay(lie.Stay);
            switch (lie.End)
            {
                case 2:
                    await peer.SendAppliedAsync(ulong.MaxValue);
                    await peer.EndedInOrderAsync();
                    return "LoadEnd, then an Applied it cannot have";
                case 3:
                    // It reads nothing and confirms nothing until its master gives it up.
                    await Task.Delay(PeerTimeout + TimeSpan.FromSeconds(1));
                    return "LoadEnd, then silence";
                case 4:
                    peer.Reset();
                    return "LoadEnd, then a reset";
                default:
                    return "LoadEnd, then a close";
            }
        }
        catch (SocketException)
        {
            return "ended";
        }
    }

    // One write after another until it is stopped: how many, and the longest.
    private static async Task<(int Writes, TimeSpan Longest)> WriteAsync(EngineDatabase master, CancellationToken stop)
    {
        var longest = TimeSpan.Zero;
        var key = 10;
        while (!stop.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            await InsertAsync(master, key++);
            var took = Stopwatch.GetElapsedTime(started);
            longest = took > longest ? took : longest;
            await Task.Delay(1, CancellationToken.None);
        }

        return (key - 10, longest);
    }

    private static (int Places, int Claims, long Bytes) Kept(EngineDatabase master)
    {
        var kept = (-1, -1, -1L);
        _ = master.TryRunMaintenanceStep(parts => kept = (parts.Delivery.CursorCount, parts.Delivery.ClaimCount, parts.Delivery.PendingBytes));
        return kept;
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;

    private sealed record Lie(int Seed, int End, int Stay);
}
