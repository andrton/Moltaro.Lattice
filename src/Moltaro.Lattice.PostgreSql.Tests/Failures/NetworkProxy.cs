using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A TCP proxy in front of the PostgreSQL server of the tests that slows, holds, drops, refuses or ends what passes, as
// a network does, without touching the server. ConnectionString is the given one with the address of the proxy. The
// gate protects the connections and what the proxy does with them; the sockets are read and written outside it. An error
// of the proxy or of its action (AtByte) that is not the loss of a peer ends the connection it met and fails DisposeAsync.
internal sealed class NetworkProxy : IAsyncDisposable
{
    // ReadyForQuery, the message that ends an answer of the server, without its last byte, the state of the transaction.
    private static readonly byte[] _ready = [(byte)'Z', 0, 0, 0, 5];

    // Sync, the message that ends a commit, behind its last statement and a few short messages.
    private static readonly byte[] _sync = [(byte)'S', 0, 0, 0, 4];
    private const int CommitEndBytes = 128;

    private readonly ProxyListener _listener;
    private readonly string _host;
    private readonly int _port;
    private readonly Lock _gate = new();
    private readonly List<Pair> _pairs = [];
    private readonly List<TcpClient> _unanswered = [];
    private readonly List<(long At, int Bytes)> _taken = [];
    private bool _refusing;
    private bool _holdingNext;
    private bool _receiving = true;
    private bool _droppingReplies;
    private byte[]? _heldFrom;
    private byte[]? _heldBehind;
    private int _answersToHeldEnd;
    private JoinedAnswers? _joined;
    private int _partsToSilence;
    private long? _bytesPerSecond;
    private long _forwarded;
    private long _actionAt;
    private Action? _action;

    // The connection that brought the server to the byte of the action, which runs it; null before.
    private Pair? _atAction;

    // The buffer, in bytes, bounds what the system takes from a client ahead of the proxy: about twice as much on each side.
    // Without one the system decides, and can take several megabytes.
    public NetworkProxy(string connectionString, int? buffer = null)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        _host = settings.Host!;
        _port = settings.Port;
        if (buffer is { } size)
        {
            settings.SocketSendBufferSize = size;
        }

        _listener = new ProxyListener(settings, ForwardAsync, buffer);
        ConnectionString = settings.ConnectionString;
    }

    public string ConnectionString { get; }

    // Whether the path went silent at the part of SilenceAtReply.
    public bool IsSilent
    {
        get
        {
            lock (_gate)
            {
                return field;
            }
        }

        private set;
    }

    // The stalled connections whose client has closed its side.
    public int Abandoned
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Count(pair => pair.Held && pair.ClientGone);
            }
        }
    }

    // The connections the proxy forwards or holds.
    public int Connections
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Count;
            }
        }
    }

    // The bytes held for the server.
    public long HeldBytes
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Sum(pair => pair.Pending.Length);
            }
        }
    }

    // Whether a commit is held to its end, so that its client has nothing of it left to send.
    public bool HoldsCommit
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Any(pair => pair.Held && EndsCommit(pair.Pending.GetBuffer().AsSpan(0, (int)pair.Pending.Length)));
            }
        }
    }

    // The bytes taken from the clients of every connection so far.
    public long Forwarded
    {
        get
        {
            lock (_gate)
            {
                return _forwarded;
            }
        }
    }

    // The bytes taken from the clients of every connection in the time given, which begins at a timestamp of Stopwatch. The
    // proxy takes no more than one buffer ahead of what the server's side takes from it.
    public long ForwardedWithin(long began, TimeSpan time)
    {
        lock (_gate)
        {
            return _taken.Where(part => part.At >= began && Stopwatch.GetElapsedTime(began, part.At) <= time).Sum(part => (long)part.Bytes);
        }
    }

    // The most bytes a second the proxy takes from the client of each connection, counted from when it is set; null
    // for no limit.
    public long? BytesPerSecond
    {
        set
        {
            lock (_gate)
            {
                _bytesPerSecond = value;
                foreach (var pair in _pairs)
                {
                    pair.Since = Stopwatch.GetTimestamp();
                    pair.Taken = 0;
                }
            }
        }
    }

    // Runs the action once, when the server has been given that many bytes of what the clients send from now on; null disarms
    // it. The connection that reaches the byte gives nothing more before, and the others pass on from then on. The action
    // runs outside the gate, on the thread that forwards, and also when the server has ended that connection.
    public void AtByte(long bytes, Action? action)
    {
        lock (_gate)
        {
            _actionAt = _forwarded + bytes;
            _action = action;
            _atAction = null;
        }
    }

    // Takes nothing more from the clients and holds new connections without an answer, as a silent network does.
    public void StopReceiving()
    {
        lock (_gate)
        {
            _receiving = false;
        }
    }

    // Drops what the server sends.
    public void DropReplies()
    {
        lock (_gate)
        {
            _droppingReplies = true;
        }
    }

    // As DropReplies, for the connection opened last that the server has answered, as StallLast chooses it.
    public void DropRepliesOfLast()
    {
        lock (_gate)
        {
            _pairs.Last(pair => pair.Answered).Unheard = true;
        }
    }

    // Holds what the server sends on the connections open now, until ReleaseReplies; later ones pass.
    public void HoldReplies()
    {
        lock (_gate)
        {
            foreach (var pair in _pairs)
            {
                pair.Replies = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    // Holds what the server sends on the connection on which the text comes first, from there on, until ReleaseReplies.
    public void HoldRepliesFrom(string text)
    {
        lock (_gate)
        {
            _heldFrom = Encoding.UTF8.GetBytes(text);
        }
    }

    // Holds the message that ends the answer of the number given, counted over all connections from now on, and what comes
    // behind it there, until ReleaseReplies. The rest of the answer passes.
    public void HoldEndOfAnswer(int answer)
    {
        lock (_gate)
        {
            _answersToHeldEnd = answer;
        }
    }

    // Keeps what the server sends from now on until it has given that many answers, and passes them on in one piece with a
    // notice of the text given behind each. Only one connection is to be answered meanwhile.
    public void JoinAnswers(int answers, string notice)
    {
        lock (_gate)
        {
            _joined = new(answers, notice);
        }
    }

    // The connections on which a reply is held.
    public int HeldReplies
    {
        get
        {
            lock (_gate)
            {
                return _pairs.Count(pair => pair.ReplyHeld);
            }
        }
    }

    public void ReleaseReplies()
    {
        lock (_gate)
        {
            foreach (var pair in _pairs)
            {
                pair.Replies?.TrySetResult();
                pair.Replies = null;
                pair.ReplyHeld = false;
            }
        }
    }

    // Closes each new connection at once and leaves those that are open.
    public void Refuse()
    {
        lock (_gate)
        {
            _refusing = true;
        }
    }

    // Holds what the clients send, until Release, and closes new connections.
    public void Stall()
    {
        lock (_gate)
        {
            _refusing = true;
            foreach (var pair in _pairs)
            {
                pair.Held = true;
            }
        }
    }

    // As Stall, for the connection opened last that the server has answered: a client that speaks no PostgreSQL can
    // connect after it, and the server ends such a connection without an answer.
    public void StallLast()
    {
        lock (_gate)
        {
            _refusing = true;
            _pairs.Last(pair => pair.Answered).Held = true;
        }
    }

    // As StallLast, for the connection whose client sends the text first, from behind that text on. Its first character does
    // not come again in it.
    public void HoldBehind(string text)
    {
        lock (_gate)
        {
            _heldBehind = Encoding.UTF8.GetBytes(text);
        }
    }

    // From now on neither side of the connection opened last that the server has answered hears anything of the other, not even
    // its end, and the proxy takes nothing more from its client, whose system is full after a while. The others pass on.
    public void SilenceLast()
    {
        lock (_gate)
        {
            _pairs.Last(pair => pair.Answered).Silent = true;
        }
    }

    // As SilenceLast, for every connection open now: a path that has lost them and takes new ones.
    public void SilenceOpen()
    {
        lock (_gate)
        {
            _pairs.ForEach(pair => pair.Silent = true);
        }
    }

    // The whole path goes silent as the server sends the part of the number given, counted over all connections from now on: that
    // part is lost already, and new connections get no answer. So a test can lose every answer in turn, over TLS as well.
    public void SilenceAtReply(int part)
    {
        lock (_gate)
        {
            _partsToSilence = part;
        }
    }

    // Ends the silent connections, as the system of a client does that has waited long enough.
    public void CutSilent()
    {
        List<Pair> pairs;
        lock (_gate)
        {
            pairs = [.. _pairs.Where(pair => pair.Silent)];
        }

        // Before the proxy reads them again: what it has not taken from the client would still pass on.
        End(pairs);
        lock (_gate)
        {
            pairs.ForEach(pair => pair.Silent = false);
        }
    }

    // Holds what the client of the connection opened next sends, until ReleaseAsync or ReleaseNextAsync. The others pass on.
    public void HoldNext()
    {
        lock (_gate)
        {
            _holdingNext = true;
        }
    }

    // New connections pass again, those held without an answer are closed, and the clients are read again.
    public void Restore()
    {
        List<TcpClient> unanswered;
        lock (_gate)
        {
            _refusing = false;
            _receiving = true;
            unanswered = [.. _unanswered];
            _unanswered.Clear();
        }

        foreach (var client in unanswered)
        {
            client.Dispose();
        }
    }

    // Ends every connection and closes each new one at once until Restore: the server is out of reach.
    public void Cut()
    {
        List<Pair> pairs;
        lock (_gate)
        {
            _refusing = true;
            pairs = [.. _pairs];
        }

        End(pairs);
    }

    // Ends the connections on which a reply is held, and leaves the others and the new ones.
    public void CutHeld()
    {
        List<Pair> pairs;
        lock (_gate)
        {
            pairs = [.. _pairs.Where(pair => pair.ReplyHeld)];
        }

        End(pairs);
    }

    // As ReleaseAsync for the connection that HoldNext held, and returns once the server has ended it, as it does after a
    // cancel request: the backend that was to be cancelled has its signal then.
    public async Task ReleaseNextAsync()
    {
        Task ended;
        lock (_gate)
        {
            ended = _pairs.Single(pair => pair.Held).Ended.Task;
        }

        await ReleaseAsync();
        await ended.WaitAsync(TestWait.Bound);
    }

    // Delivers what Stall or HoldNext held, and ends the connections whose client has left.
    public async Task ReleaseAsync()
    {
        List<Pair> held;
        lock (_gate)
        {
            _holdingNext = false;
            held = _pairs.Where(pair => pair.Held).ToList();
        }

        foreach (var pair in held)
        {
            byte[] pending;
            bool gone;
            lock (_gate)
            {
                pending = pair.Pending.ToArray();
                pair.Pending.SetLength(0);
                pair.Held = false;
                gone = pair.ClientGone;
            }

            try
            {
                if (pending.Length > 0)
                {
                    await pair.ServerStream.WriteAsync(pending);
                }

                if (gone)
                {
                    pair.ServerSocket.Shutdown(SocketShutdown.Send);
                }
            }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
            {
                // The server ended the connection.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _listener.DisposeAsync();

        // Every connection has ended with its forwarding; these have none.
        _unanswered.ForEach(client => client.Dispose());
    }

    private static void End(List<Pair> pairs)
    {
        foreach (var pair in pairs)
        {
            pair.Client.Dispose();
            pair.ServerStream.Dispose();
        }
    }

    private async Task ForwardAsync(TcpClient client)
    {
        lock (_gate)
        {
            if (_refusing)
            {
                client.Dispose();
                return;
            }

            if (!_receiving)
            {
                _unanswered.Add(client);
                return;
            }
        }

        NetworkStream server;
        try
        {
            server = new NetworkStream(await SystemPort.ConnectAsync(new DnsEndPoint(_host, _port), token: _listener.Stopping), ownsSocket: true);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The server is not there, or the proxy ended.
            client.Dispose();
            return;
        }

        // A connection that a cut or a stall meets while the proxy dials the server is new, and closed.
        var pair = new Pair(client, server);
        bool refused;
        lock (_gate)
        {
            refused = _refusing;
            if (!refused)
            {
                pair.Held = _holdingNext;
                _holdingNext = false;
                _pairs.Add(pair);
            }
        }

        if (refused)
        {
            client.Dispose();
            server.Dispose();
            return;
        }

        var toServer = ToServerAsync(pair);
        var toClient = ToClientAsync(pair);
        if ((await Task.WhenAny(toServer, toClient)).IsFaulted)
        {
            // The other direction would go on without this one.
            End([pair]);
        }

        try
        {
            await Task.WhenAll(toServer, toClient);
        }
        finally
        {
            lock (_gate)
            {
                _pairs.Remove(pair);
            }

            End([pair]);
            pair.Ended.SetResult();
        }
    }

    private async Task ToServerAsync(Pair pair)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var allowed = await AllowanceAsync(pair, buffer.Length);
                var read = await pair.ClientStream.ReadAsync(buffer.AsMemory(0, allowed), _listener.Stopping);
                if (read == 0)
                {
                    break;
                }

                bool held;
                var passing = 0;
                lock (_gate)
                {
                    pair.Taken += read;
                    _forwarded += read;
                    _taken.Add((Stopwatch.GetTimestamp(), read));
                    if (_action is not null && _forwarded >= _actionAt)
                    {
                        _atAction ??= pair;
                    }

                    held = pair.Held;
                    if (held)
                    {
                        pair.Pending.Write(buffer, 0, read);
                    }
                    else
                    {
                        passing = Passing(pair, buffer.AsSpan(0, read));
                    }
                }

                var given = held || await GiveAsync(pair, buffer.AsMemory(0, passing));
                if (given && !held && passing < read)
                {
                    HoldRest(pair, buffer.AsSpan(passing, read - passing));
                }

                RunDueAction(pair);
                if (!given)
                {
                    break;
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The client left.
        }

        bool stillHeld;
        lock (_gate)
        {
            pair.ClientGone = true;
            stillHeld = pair.Held;
        }

        if (!stillHeld)
        {
            try
            {
                pair.ServerSocket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
                // Already ended.
            }
        }
    }

    // False when the server has ended the connection.
    private async Task<bool> GiveAsync(Pair pair, ReadOnlyMemory<byte> sent)
    {
        try
        {
            await pair.ServerStream.WriteAsync(sent, _listener.Stopping);
            return true;
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    // Under the gate: how much of what the client sent passes, up to the end of the text of HoldBehind.
    private int Passing(Pair pair, ReadOnlySpan<byte> sent)
    {
        for (var index = 0; _heldBehind is { } text && index < sent.Length; index++)
        {
            if (sent[index] != text[pair.Matched])
            {
                pair.Matched = 0;
            }

            if (sent[index] == text[pair.Matched])
            {
                pair.Matched++;
            }

            if (pair.Matched == text.Length)
            {
                _heldBehind = null;
                return index + 1;
            }
        }

        return sent.Length;
    }

    private void HoldRest(Pair pair, ReadOnlySpan<byte> rest)
    {
        lock (_gate)
        {
            _refusing = true;
            pair.Held = true;
            pair.Pending.Write(rest);
        }
    }

    private void RunDueAction(Pair pair)
    {
        Action due;
        lock (_gate)
        {
            if (_action is null || _atAction != pair)
            {
                return;
            }

            due = _action;
            _action = null;
        }

        try
        {
            due();
        }
        catch (Exception error)
        {
            // An error of a socket in the action must not pass for a client that left.
            throw new InvalidOperationException("The action at a byte of the proxy failed.", error);
        }
    }

    // Waits until the proxy may take more from the client of the connection, and returns how much: nothing while it
    // has stopped receiving, what the rate allows since it was set, and a whole buffer without a rate.
    private async Task<int> AllowanceAsync(Pair pair, int most)
    {
        while (true)
        {
            long allowed;
            lock (_gate)
            {
                allowed = !_receiving || pair.Silent
                    ? 0
                    : _bytesPerSecond is { } rate
                        ? (long)(rate * Stopwatch.GetElapsedTime(pair.Since).TotalSeconds) - pair.Taken
                        : most;
                if (_action is not null && _atAction is null)
                {
                    allowed = Math.Min(allowed, _actionAt - _forwarded);
                }
            }

            if (allowed > 0)
            {
                return (int)Math.Min(allowed, most);
            }

            await Task.Delay(1, _listener.Stopping);
        }
    }

    private async Task ToClientAsync(Pair pair)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = await pair.ServerStream.ReadAsync(buffer, _listener.Stopping);
                if (read == 0)
                {
                    break;
                }

                var answer = Joined(buffer.AsMemory(0, read));
                if (answer.IsEmpty)
                {
                    continue;
                }

                bool dropping;
                Task? released;
                var passing = 0;
                lock (_gate)
                {
                    pair.Answered = true;
                    if (_answersToHeldEnd > 0 && EndsAnswer(answer.Span) && --_answersToHeldEnd == 0)
                    {
                        passing = answer.Length - _ready.Length - 1;
                        pair.Replies = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    if (_heldFrom is { } text && answer.Span.IndexOf(text) >= 0)
                    {
                        _heldFrom = null;
                        pair.Replies = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    if (_partsToSilence > 0 && --_partsToSilence == 0)
                    {
                        _receiving = false;
                        _pairs.ForEach(open => open.Silent = true);
                        IsSilent = true;
                    }

                    dropping = _droppingReplies || pair.Unheard || pair.Silent;
                    released = pair.Replies?.Task;
                    pair.ReplyHeld = released is not null;
                }

                if (passing > 0)
                {
                    await AnswerAsync(pair, answer[..passing]);
                }

                if (released is not null)
                {
                    await released.WaitAsync(_listener.Stopping);
                }

                if (!dropping)
                {
                    await AnswerAsync(pair, answer[passing..]);
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The server ended the connection.
        }

        lock (_gate)
        {
            if (pair.Silent)
            {
                return;
            }
        }

        try
        {
            pair.ClientSocket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // Already ended.
        }
    }

    // What passes on of a part of an answer: the part, or with JoinAnswers nothing until all the answers have come.
    private ReadOnlyMemory<byte> Joined(ReadOnlyMemory<byte> part)
    {
        lock (_gate)
        {
            if (_joined is null)
            {
                return part;
            }

            var whole = _joined.Add(part.Span);
            if (whole is not null)
            {
                _joined = null;
            }

            return whole;
        }
    }

    private static bool EndsCommit(ReadOnlySpan<byte> held) =>
        held.EndsWith(_sync) && held[^Math.Min(held.Length, CommitEndBytes)..].IndexOf("COMMIT"u8) >= 0;

    // The server sends a short answer at once, so that its end is the end of what is read.
    private static bool EndsAnswer(ReadOnlySpan<byte> answer) =>
        answer.Length > _ready.Length && answer[^(_ready.Length + 1)..^1].SequenceEqual(_ready);

    private async Task AnswerAsync(Pair pair, ReadOnlyMemory<byte> answer)
    {
        try
        {
            await pair.ClientStream.WriteAsync(answer, _listener.Stopping);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            // The client left; what the server says is dropped until the server ends the connection.
        }
    }

    private sealed class Pair(TcpClient client, NetworkStream server)
    {
        public TcpClient Client { get; } = client;

        // Taken once: TcpClient gives no stream any more once a write to a side that has left failed, and what that side
        // had sent before still passes on, with its end.
        public NetworkStream ClientStream { get; } = client.GetStream();
        public NetworkStream ServerStream { get; } = server;

        // Taken once as well: a TcpClient that was disposed gives null in place of its socket.
        public Socket ClientSocket { get; } = client.Client;
        public Socket ServerSocket { get; } = server.Socket;

        public MemoryStream Pending { get; } = new();
        public bool Held { get; set; }

        // How much of the text of HoldBehind the client has sent last.
        public int Matched { get; set; }

        public bool Answered { get; set; }
        public bool Unheard { get; set; }
        public bool Silent { get; set; }
        public bool ClientGone { get; set; }

        // Once both sides have ended.
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Set while the replies are held, and whether one waits for it.
        public TaskCompletionSource? Replies { get; set; }
        public bool ReplyHeld { get; set; }

        // Since when the rate counts, and what the proxy has taken from the client since.
        public long Since { get; set; } = Stopwatch.GetTimestamp();
        public long Taken { get; set; }
    }
}
