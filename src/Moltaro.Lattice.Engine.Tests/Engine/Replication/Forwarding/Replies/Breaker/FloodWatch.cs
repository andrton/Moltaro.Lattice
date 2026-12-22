using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.Breaker;

// The wait of a flood probe on the master of ReplyNodes, and what the master showed during it, for the message of a
// wait that fails: the requests taken and the pauses of its reading, at every look, and at the last look what its one
// connection owes and where the stream of the peer stood, read from the internals of the engine (ConnectionProbe), and on
// Linux what TCP of the system counted meanwhile. It asserts nothing of the master.
internal sealed class FloodWatch(ReplyNodes nodes, int taken)
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    private const string TcpMemory = "/proc/sys/net/ipv4/tcp_mem";

    // A master that takes a request now and then yet never reaches the condition fails within this.
    private static readonly TimeSpan Total = 5 * TestWait.Bound;

    // The counters of TCP that tell of lost segments and of its memory (SystemTcp).
    private static readonly string[] TcpCountersShown =
        ["RetransSegs", "TCPTimeouts", "TCPMemoryPressures", "PruneCalled", "RcvPruned", "TCPRcvQDrop", "TCPBacklogDrop", "TCPZeroWindowDrop", "TCPAbortOnMemory"];

    private readonly Stopwatch _watched = Stopwatch.StartNew();

    private int _looks;

    private TimeSpan _lastLook;

    private int _accepted;

    private int _changes;

    private TimeSpan _lastChange;

    private bool _paused;

    private int _pauses;

    private TimeSpan _pausedFor;

    private bool _grows;

    private TimeSpan _grewFor;

    private bool _pieceWaits;

    private TimeSpan _pieceWaitedFor;

    private bool _budgetWaits;

    private TimeSpan _budgetWaitedFor;

    private TimeSpan _lastProgress;

    // On Linux, the counters of TCP of the whole system when the watch began; null elsewhere.
    private readonly Dictionary<string, long>? _tcpAtStart = TcpCounters();

    // Fails with the message and what the master showed after TestWait.Bound without progress: no request taken, no pause
    // begun or ended, or after Total with progress. Settling takes tens of seconds even on an idle machine, since at a nearly
    // full budget the reading pauses for memory and to catch up (docs/design/milestone-1-engine-contract.md, "A pause of the
    // reading").
    public async Task HoldsAsync(Func<bool> condition, string failure)
    {
        while (true)
        {
            if (Look())
            {
                _lastProgress = _watched.Elapsed;
            }

            if (condition())
            {
                return;
            }

            if (_watched.Elapsed - _lastProgress > TestWait.Bound || _watched.Elapsed > Total)
            {
                Assert.Fail($"{failure} {Describe()}");
            }

            await Task.Delay(1);
        }
    }

    // Whether the master progressed since the last look.
    private bool Look()
    {
        var now = _watched.Elapsed;
        var accepted = nodes.Accepted - taken;
        var connection = Connection();
        var pause = connection is null ? null : PauseOf(connection);
        var paused = pause?.Since is not null;
        var grows = pause?.Grows ?? false;
        var pieceWaits = connection is not null && PieceWaits(connection);
        var budgetWaits = nodes.Master.Budget.HasWaiter;

        if (_looks > 0)
        {
            var since = now - _lastLook;
            _pausedFor += _paused ? since : TimeSpan.Zero;
            _grewFor += _grows ? since : TimeSpan.Zero;
            _pieceWaitedFor += _paused && _pieceWaits ? since : TimeSpan.Zero;
            _budgetWaitedFor += _paused && _budgetWaits ? since : TimeSpan.Zero;

            if (accepted != _accepted)
            {
                _changes++;
                _lastChange = now;
            }
        }

        if (paused && !_paused)
        {
            _pauses++;
        }

        var progressed = accepted != _accepted || paused != _paused;
        _looks++;
        _lastLook = now;
        _accepted = accepted;
        _paused = paused;
        _grows = grows;
        _pieceWaits = pieceWaits;
        _budgetWaits = budgetWaits;
        return progressed;
    }

    private string Describe()
    {
        var watched = _watched.Elapsed;
        var lines = new List<string>
        {
            $"Over {Seconds(watched)} and {_looks} looks the master took {_accepted} requests of the flood; that count changed at {_changes} looks, the last {Seconds(watched - _lastChange)} before the end, "
                + $"and its last progress came {Seconds(watched - _lastProgress)} before the end.",
            $"Its reading paused {_pauses} times, {Seconds(_pausedFor)} in all; a send waited during {Seconds(_grewFor)} of that, "
                + $"a piece of this connection waited in the line of memory during {Seconds(_pieceWaitedFor)}, and the budget had a waiter during {Seconds(_budgetWaitedFor)}.",
        };

        var budget = nodes.Master.Budget;
        if (Connection() is { } connection)
        {
            var pause = PauseOf(connection);
            lines.Add($"At the last look it owed {Owed(connection)}; {ConnectionProbe.Frames(connection).PendingBytes} bytes of frames waited to be sent; "
                + $"the count of the pause was {Seconds(CountOf(pause))} of SlowPeerTimeout, {Seconds(ReplyNodes.SlowPeerTimeout)}, and {(pause.Grows ? "grew" : "did not grow")}; "
                + $"a piece {(PieceWaits(connection) ? "waited" : "did not wait")} in the line of memory, and the budget charged {budget.Charged} bytes of {budget.Limit}.");
            lines.Add(Stream(connection));
        }
        else
        {
            lines.Add("At the last look the master ran no connection.");
        }

        var set = nodes.Peer.Peer.ReceiveBufferSet is { } bytes ? $"{bytes} were set" : "none was set, so the system sizes it";
        lines.Add($"The receive buffer of the peer's socket is {nodes.Peer.Peer.ReceiveBufferSize} bytes; {set}.");
        if (_tcpAtStart is not null)
        {
            lines.Add(SystemTcp(_tcpAtStart));
        }

        return string.Join(" ", lines);
    }

    // Where the stream of the peer stood: the frames the peer handed its socket in sends that completed, those the
    // master received, and the bytes that had arrived at the master and were not taken.
    private string Stream(ChildConnection connection)
    {
        var frames = ConnectionProbe.Frames(connection);
        var received = (ulong)typeof(FrameConnection).GetField("_expected", Private)!.GetValue(frames)! - 1;
        var unread = frames.ArrivedBytes - frames.TakenBytes;

        return $"The peer had handed its socket {nodes.Peer.Peer.NextStreamSequence - 1} frames of its stream in sends that completed, the master had received "
            + $"{received}, and {unread} bytes had arrived at the master and were not taken, {(frames.HoldsFrame ? "a whole frame" : "no whole frame")} among them.";
    }

    // What TCP of the whole system counted during the wait that tells of lost segments and of its memory: the counters
    // that changed, and the memory it held at the end against tcp_mem, in pages, which only the first network
    // namespace has: a container has none.
    private static string SystemTcp(Dictionary<string, long> atStart)
    {
        var now = TcpCounters()!;
        var changed = TcpCountersShown
            .Where(name => now.ContainsKey(name) && now[name] != atStart[name])
            .Select(name => $"{name} +{now[name] - atStart[name]}");
        var memory = File.ReadAllLines("/proc/net/sockstat").Single(line => line.StartsWith("TCP:", StringComparison.Ordinal));
        var limits = File.Exists(TcpMemory) ? $"tcp_mem is {File.ReadAllText(TcpMemory).Trim()}" : "tcp_mem is not in this network namespace";

        return $"During the wait TCP of the system counted {string.Join(", ", changed.DefaultIfEmpty("none of " + string.Join(", ", TcpCountersShown)))}; "
            + $"at the end, {memory}, and {limits}.";
    }

    // On Linux, the counters of Tcp in /proc/net/snmp and of TcpExt in /proc/net/netstat by name, each file a line of
    // names followed by a line of values; null elsewhere.
    private static Dictionary<string, long>? TcpCounters()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        var counters = new Dictionary<string, long>();
        foreach (var file in new[] { "/proc/net/snmp", "/proc/net/netstat" })
        {
            var lines = File.ReadAllLines(file);
            for (var index = 0; index + 1 < lines.Length; index += 2)
            {
                var names = lines[index].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var values = lines[index + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (names.Length > 1 && names[0] is "Tcp:" or "TcpExt:")
                {
                    for (var place = 1; place < names.Length; place++)
                    {
                        counters[names[place]] = long.Parse(values[place], CultureInfo.InvariantCulture);
                    }
                }
            }
        }

        return counters;
    }

    private ChildConnection? Connection() => ConnectionProbe.Connections(nodes.Master).SingleOrDefault();

    // A piece of the connection is in the line of memory: its turn holds a place there with the rank of a piece
    // (LoadTurn.ReservePieceAsync), read without the lock of the turns.
    private static bool PieceWaits(ChildConnection connection) =>
        typeof(ChildConnection).GetField("_turn", Private)!.GetValue(connection) is LoadTurn { MemoryPlace: not null, MemoryRank: MemoryRankEnum.Piece };

    private static ReadingPause PauseOf(ChildConnection connection) =>
        (ReadingPause)typeof(ChildConnection).GetField("_pause", Private)!.GetValue(connection)!;

    private static TimeSpan CountOf(ReadingPause pause)
    {
        var gate = (Lock)typeof(ReadingPause).GetField("_gate", Private)!.GetValue(pause)!;

        lock (gate)
        {
            return (TimeSpan)typeof(ReadingPause).GetField("_count", Private)!.GetValue(pause)!;
        }
    }

    // The replies recorded and not sent, by kind, and the uncharged ones whose request has no outcome yet.
    private static string Owed(ChildConnection connection)
    {
        var replies = (RecordedReplies)typeof(ChildConnection).GetField("_replies", Private)!.GetValue(connection)!;
        var gate = (Lock)typeof(RecordedReplies).GetField("_gate", Private)!.GetValue(replies)!;
        var queue = (Queue<RecordedReply>)typeof(RecordedReplies).GetField("_queue", Private)!.GetValue(replies)!;
        var unanswered = typeof(RecordedReplies).GetField("_unanswered", Private)!.GetValue(replies)!;
        var charged = 0;
        var uncharged = 0;
        var refusals = 0;
        int unansweredCount;

        lock (gate)
        {
            foreach (var reply in queue)
            {
                charged += reply.Charge != 0 ? 1 : 0;
                uncharged += reply.Charge == 0 ? 1 : 0;
                refusals += reply.Refusal is not null ? 1 : 0;
            }

            unansweredCount = (int)unanswered.GetType().GetField("_count", Private)!.GetValue(unanswered)!;
        }

        return $"{charged} charged replies and {uncharged} uncharged, {refusals} of them refusals, and {unansweredCount} uncharged without an outcome yet";
    }

    private static string Seconds(TimeSpan span) => $"{span.TotalSeconds:F2} s";
}
