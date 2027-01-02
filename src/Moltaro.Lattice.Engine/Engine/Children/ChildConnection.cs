using System.Buffers.Binary;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// One connection that a master accepted, and the node at its other end, from its Hello to the end of the
// connection: its steps, its replies, the close of the master, its waits, what it guarantees and how it ends
// are docs/design/milestone-1-engine-contract.md, "A connection on the master". Two tasks run on it, one
// sending (DeliverAsync), one receiving (ReceiveAsync). Its registration and its end are protected by the
// lock of the writes; no lock and no slot of the epoch table is held while bytes are sent.
internal sealed class ChildConnection
{
    // How soon an idle sender that found the lock of the writes held tries again to give its child the current
    // generation; maintenance and writes advance a due one too whenever the lock is free.
    private static readonly TimeSpan DueGenerationRetry = TimeSpan.FromSeconds(1);

    // What a connection holds beyond the buffers of its handshake: its full frame buffers and the scratch of its receiver
    // of requests with the starts of the most descriptors of the schema.
    private readonly long _streamBytes;

    // What it holds besides from its turn to the end of its load: the payload of the framer and the first piece of the copy
    // buffer with its list. Its turn reserves both before the capture (LoadTurn.ReserveAsync).
    private static readonly long LoadBytes = RootFramer.PayloadBytes + TransferBuffer.FirstPieceBytes;

    private readonly FrameConnection _connection;
    private long _generation;

    private readonly Capture _capture;

    private readonly ForwardedWrites _writes;

    private readonly LoadTurns _turns;

    // The heartbeats of this node: their clock and the interval the child asked for.
    private readonly TimeProvider _silenceTime;
    private TimeSpan _heartbeatInterval;

    // How long this node waits for the next byte of the child in the stream.
    private readonly TimeSpan _silenceTimeout;

    // The replies owed to the child, which the sender sends.
    private readonly RecordedReplies _replies;
    private readonly MasterLockConnection _locks;
    private readonly LockReplies _lockReplies;

    // The pause of the reading from the child, which the receiver begins and ends.
    private readonly ReadingPause _pause;

    private readonly EngineTestInputs? _inputs;

    // Ends the older connections of the child of the Hello; false when this one is out of date.
    private readonly Func<ChildConnection, Guid, bool> _endOlder;

    // Cancelled when the master ends and every reply it owes the child is recorded (FinishAsync): the steps before the
    // stream end at once, and the sender of the stream finishes its work.
    private readonly CancellationTokenSource _finishing = new();

    // A reset interrupts even a pending send in a draining stream.
    private readonly CancellationTokenSource _ending = new();

    private readonly TaskCompletionSource _introduced = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Registration and reset share the lock of the writes. A peer can time out
    // before the Hello has arrived or while it is still copying the load.
    private DeliveryCursor? _cursor;

    private bool _ended;

    // Set by the sender when it adds the frame Closed; the receiver drops every request from then on.
    private volatile bool _closed;

    // Test hooks run outside the locks of the connection.
    private readonly Func<CancellationToken, ValueTask>? _beforeReplyDrain;

    private readonly Action<ulong>? _beforeAcknowledgement;

    public ChildConnection(Socket socket, long number, Capture capture, ForwardedWrites writes, LoadTurns turns,
        Func<ChildConnection, Guid, bool> endOlder, Func<long, bool> graceExpired, TimeSpan silenceTimeout, EngineTestInputs? testInputs)
    {
        Number = number;
        _endOlder = endOlder;
        _capture = capture;
        _writes = writes;
        _streamBytes = FrameConnection.FullBufferBytes + BlockImport.ScratchBytes + BlockImport.StartsBytes(writes.Tables.MostDescriptors);
        _turns = turns;
        _silenceTime = testInputs?.SilenceTime ?? TimeProvider.System;
        _silenceTimeout = silenceTimeout;
        _inputs = testInputs;
        _beforeReplyDrain = testInputs?.BeforeMasterReplyDrain;
        _beforeAcknowledgement = testInputs?.BeforeMasterAcknowledgement;
        var deadline = new PeerDeadline(capture.Tail.Time, capture.Tail.PeerTimeout, Reset, graceExpired);
        _pause = new ReadingPause(writes.OperationTime, capture.Tail.PeerTimeout, Reset);
        _connection = new FrameConnection(socket, writes.Budget, deadline, testInputs?.BeforeMasterSend, CheckDelivery, _pause,
            testInputs?.SocketReceive);
        _locks = new MasterLockConnection(writes.Locks, writes.Clock, writes.Budget);
        _lockReplies = new LockReplies(capture.Tail, writes.Budget, testInputs?.BeforeMasterLockReply);
        _replies = new RecordedReplies(capture.Tail, writes.Budget)
        {
            Locks = _lockReplies,
            Reset = Reset,
            BeforeRecord = testInputs?.BeforeReplyRecord,
        };
    }

    // The place of the connection in the order in which the listener accepted them, and the number the child of its Hello
    // drew for its instance, null before. It is set once, before the child is registered, under the lock of the listener,
    // which reads it of other connections (ChildListener.EndOlder).
    public long Number { get; }

    public Guid? Instance { get; set; }

    // Completes once the peer has said its Hello or, when it never does, once the connection has ended and its
    // descriptor is free.
    public Task Introduced => _introduced.Task;

    // The place of the connection among the turns, from its Hello until its capture or the connection ends, and in
    // the line of memory afterwards, where a piece of a request waits (RequestReceiver).
    private LoadTurn? _turn;

    // The framer of the load and the buffer of the roots it copies, from the turn of the child to the end of its
    // load, and the receiver of forwarded requests, from the turn until the connection ends, for the inspection
    // of what the connection holds (ReportHeld).
    private RootFramer? _framer;

    private TransferBuffer? _copies;

    private RequestReceiver? _requests;

    // A claim revoked under the lock of the writes, an expired deadline, or a reply that could not be recorded
    // ends the connection by reset, outside that lock.
    public void Reset() => End(inOrder: false);

    private void End(bool inOrder)
    {
        lock (_capture.Tail.Writes)
        {
            if (_ended)
            {
                return;
            }

            // End and registration share the lock connection gate. The order
            // here is writes, connection, name segment, never the reverse.
            _locks.End();
            _ended = true;

            // A child that ended the connection in order has closed. After any other end it may come back, and what it
            // claims is left for it in this hold, so that no write is published between the two.
            if (_cursor is { } cursor)
            {
                if (inOrder)
                {
                    _capture.Tail.Unsubscribe(cursor);
                }
                else
                {
                    _capture.Tail.Leave(cursor, Instance!.Value);
                }
            }
        }

        _lockReplies.End();
        _replies.End();
        if (inOrder)
        {
            _connection.Dispose();
        }
        else
        {
            _connection.Reset();
            _ending.Cancel();
            _finishing.Cancel();
        }
    }

    // Releases the buffers of the connection, once its loops are done with them.
    public void ReleaseBacking() => _connection.ReleaseBacking();

    // For the inspection of the tests (EngineDatabase.InspectHeld), between two steps of the
    // connection: the arrays of its frame buffers, of the load in progress and of the request being received.
    public void ReportHeld(List<HeldArray> held)
    {
        _connection.ReportHeld(held);
        _framer?.ReportHeld(held);
        _copies?.ReportHeld(held);
        _requests?.ReportHeld(held);
    }

    // Under the lock of the writes, for the tests (EngineDatabase.UnderWay). A reply the sender has taken and not added to
    // its frames yet shows here in nothing: its request is still unanswered at the child.
    public void ReportActivity(EngineActivity activity)
    {
        activity.Mark(_connection);
        if (_ended || _cursor is not { Block: not null } cursor)
        {
            activity.AddIf(true, "a connection of a child begins or ends");
            return;
        }

        activity.AddIf(cursor.Capturing || cursor.Loading || _connection.SendDeadlineRests, "a child loads");
        activity.AddIf(_capture.Tail.HasTransaction(cursor), "a transaction is not sent to a child");
        activity.AddIf(cursor.Acknowledged < cursor.Sent, "a child has not confirmed a transaction");
        activity.AddIf(_replies.HasReplies, "a reply is not sent to a child");
        activity.AddIf(_connection.PendingBytes != 0, "a send to a child has not ended");

        // The charge of a request goes from the receiver to the registration of its write: read in this order, it is not missed.
        activity.AddIf(_requests?.HoldsRequest == true, "the master still holds a request of a child");
        activity.AddIf(_locks.HasRegistrations, "a write of a child still holds its request");
    }

    // The master ends (docs/design/milestone-1-engine-contract.md, "A connection on the master"): the connection takes no
    // more writes. Closed tells the child that a write without a reply did not run, so only once every write taken has its
    // reply recorded does the sender send what it owes, then Closed, and end its side in order. A connection that ends
    // before that, as one does whose reply could not be recorded, says nothing.
    public async Task FinishAsync()
    {
        _locks.End();

        try
        {
            await _locks.Settlement.WaitAsync(_ending.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _finishing.Cancel();
    }

    // Serves the peer until the connection ends (docs/design/milestone-1-engine-contract.md, "A connection on
    // the master"). It never fails: a connection has no caller to report to, and its end is the whole of what a
    // failure does to it.
    public async Task RunAsync()
    {
        var inOrder = false;
        var finishing = _finishing.Token;
        using var watching = new CancellationTokenSource();
        var watch = Task.CompletedTask;

        try
        {
            var hello = await ReceiveHelloAsync(finishing).ConfigureAwait(false);

            if (hello.Kind != FrameKindEnum.Hello)
            {
                return;
            }

            _introduced.TrySetResult();
            var peer = FrameCodec.ReadHelloBody(new(hello.Payload));

            var refusal = HelloCheck.RefusalOfChild(_capture.Hello, peer, out var otherName);

            // A child of another database has its reply at once, before a turn, and refuses this master for its name
            // (Child.MasterConnector). It needs no leaderships, which the buffers of the handshake may not hold. The connection ends
            // in order, so that no reset overtakes the reply.
            if (otherName)
            {
                _connection.AddHello(FrameKindEnum.HelloReply, _capture.Hello with { Leaderships = LeadershipLine.Empty });
                await _connection.SendAsync(finishing).ConfigureAwait(false);
                inOrder = true;

                return;
            }

            if (refusal is { } reason)
            {
                _connection.AddRefuse(reason);
                await _connection.SendAsync(finishing).ConfigureAwait(false);
                inOrder = true;

                return;
            }

            _heartbeatInterval = TimeSpan.FromMilliseconds(peer.HeartbeatIntervalMilliseconds);

            if (!_endOlder(this, peer.Instance))
            {
                return;
            }

            if (peer.HoldsDatabase)
            {
                inOrder = await ResumeAsync(peer, finishing).ConfigureAwait(false);

                return;
            }

            watch = WatchAsync(watching.Token);
            await TakeTurnAsync(finishing).ConfigureAwait(false);
            await watching.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);

            CaptureStart start;
            lock (_capture.Tail.Writes)
            {
                if (_ended)
                {
                    return;
                }

                start = _capture.Register(Reset);
                _cursor = start.Cursor;
            }

            _connection.AddHello(FrameKindEnum.HelloReply, _capture.Hello);
            await SchemaTransfer.AddAsync(_connection, _capture.SavedSchema, start.Counts, finishing).ConfigureAwait(false);

            var readiness = await LoadAsync(start, finishing).ConfigureAwait(false);

            inOrder = await StreamAsync(start.Cursor, readiness).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection ends, whatever ended it (docs/design/milestone-1-engine-contract.md, "A connection
            // on the master"): a peer that is gone, a frame that is not valid, the close of the master, the end
            // of a wait for a turn or for memory, or the database refusing to be read after a close or a fault.
            // Nothing else depends on it.
        }
        finally
        {
            await watching.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
            _framer?.Dispose();
            _copies?.Dispose();
            _requests?.Dispose();
            _pause.Dispose();

            // The buffers go before the socket, so that a peer that sees the end finds nothing held for it, and
            // the turn goes last, so that the next load starts only once this capture has ended and its memory
            // is back.
            ReleaseBacking();
            End(inOrder);
            _introduced.TrySetResult();
            _turn?.Dispose();
        }
    }

    // A child that comes back: it goes on from what it has applied, without a turn, a schema or a root, or is refused
    // because only a load can bring it on. It is registered first and takes its memory after that, so that what it lacks is
    // held from the hold that decided. True when the connection ends in order.
    private async Task<bool> ResumeAsync(HelloBody peer, CancellationToken finishing)
    {
        (DeliveryCursor Cursor, ulong Readiness)? resumed;
        lock (_capture.Tail.Writes)
        {
            if (_ended)
            {
                return false;
            }

            resumed = _capture.Resume(peer, Reset);
            _cursor = resumed?.Cursor;
        }

        _capture.Tail.ResetRevoked();

        if (resumed is not { Cursor: var cursor, Readiness: var readiness })
        {
            _connection.AddRefuse(RefuseReasonEnum.Position);
            await _connection.SendAsync(finishing).ConfigureAwait(false);

            return true;
        }

        _turn = _turns.WithoutTurn();
        await WhileWatchedAsync(_turn.ReserveResumeAsync(_streamBytes, finishing)).ConfigureAwait(false);
        TakeBuffers(loads: false);

        _connection.AddHello(FrameKindEnum.HelloReply, _capture.Hello);
        AddLoadEnd(peer.Sequence, readiness, roots: 0);
        await _connection.SendAsync(finishing).ConfigureAwait(false);

        return await StreamAsync(cursor, peer.Sequence).ConfigureAwait(false);
    }

    // The first frame of the peer. A child sends its Hello as soon as it has connected, so a third of the
    // SlowPeerTimeout is for the whole frame.
    private async ValueTask<ReceivedFrame> ReceiveHelloAsync(CancellationToken finishing)
    {
        var time = _capture.Tail.PeerTimeout / 3;
        await using var reading = new ReadProgress(_capture.Tail.Time, time, finishing,
            _inputs?.BeforeHelloRead, beforeDecision: _inputs?.BeforeHelloDecision);
        reading.EndAfter(time);

        return await _connection.ReceiveAsync(reading, finishing).ConfigureAwait(false);
    }

    // Joins the line of the turns (LoadTurns) and tells the child of every turn that frees for another
    // (Waiting); at its turn, reserves the memory of its load and gives it to the buffers of the load.
    // TimeoutException at the master's OpenTimeout.
    private async Task TakeTurnAsync(CancellationToken finishing)
    {
        _turn = _turns.Join();

        while (!await _turn.WaitAsync(finishing).ConfigureAwait(false))
        {
            _connection.Add(FrameKindEnum.Waiting, 0, []);
            await _connection.SendAsync(finishing).ConfigureAwait(false);
        }

        await _turn.ReserveAsync(_streamBytes + LoadBytes, finishing).ConfigureAwait(false);
        TakeBuffers(loads: true);
    }

    // Waits for memory with the child watched, which ends the wait with the connection once the child has left.
    private async Task WhileWatchedAsync(Task waiting)
    {
        using var watching = new CancellationTokenSource();
        var watch = WatchAsync(watching.Token);

        try
        {
            await waiting.ConfigureAwait(false);
        }
        finally
        {
            await watching.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    // From its Hello until LoadEnd a child sends nothing: while its connection waits for a turn or for memory,
    // a byte or the end of the connection means that it left, and the connection ends with its place or turn.
    private async Task WatchAsync(CancellationToken stop)
    {
        try
        {
            await _connection.WaitForPeerAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            // A reset, or the end of the socket: the child has left.
        }

        Reset();
    }

    // Once their bytes are reserved: the buffers of the stream take theirs (_streamBytes), and those of the load of a child
    // that loads (LoadBytes).
    private void TakeBuffers(bool loads)
    {
        var budget = _writes.Budget;
        var left = loads ? _streamBytes + LoadBytes : _streamBytes;

        try
        {
            _connection.TakeFullBuffers();
            left -= FrameConnection.FullBufferBytes;
            var descriptors = _writes.Tables.MostDescriptors;
            _requests = new RequestReceiver(_writes, new BlockImport(_writes.Arena, reserved: true, descriptors), _replies, _turn!, _connection,
                _pause, _capture.Tail.PeerTimeout, _locks, Reset, _inputs);
            left -= BlockImport.ScratchBytes + BlockImport.StartsBytes(descriptors);
            if (!loads)
            {
                return;
            }

            _framer = new RootFramer(_connection, budget);
            left -= RootFramer.PayloadBytes;

            var copies = new TransferBuffer(budget);
            copies.TakeReservedPiece();
            _copies = copies;
            left -= TransferBuffer.FirstPieceBytes;
        }
        finally
        {
            // Only an allocation that failed leaves bytes that no buffer took.
            if (left != 0)
            {
                budget.Release(left);
            }
        }
    }

    // Sends the whole database from the start of the capture, and LoadEnd; returns R. The turn frees once the
    // capture has ended.
    private async Task<ulong> LoadAsync(CaptureStart start, CancellationToken closing)
    {
        await _connection.SendAsync(closing).ConfigureAwait(false);

        var framer = _framer!;
        var buffer = _copies!;

        for (var slot = 0; slot < start.SlotExtent; slot++)
        {
            if (await CopyAsync((uint)slot, buffer, closing).ConfigureAwait(false))
            {
                await framer.AddAsync(buffer, closing).ConfigureAwait(false);
            }
        }

        await framer.FlushAsync(closing).ConfigureAwait(false);
        var roots = framer.Roots;

        // The framer and the copy buffer are released, and no longer reported, before LoadEnd is sent: a child
        // may be Ready as soon as it has LoadEnd, and from then on the master holds no charge for the buffers of
        // its load. The framer copies each root into its own payload and the connection's frames before AddAsync
        // returns, and the last flush copies the last payload into the connection's frames, so nothing reads
        // either after it.
        _framer = null;
        _copies = null;
        framer.Dispose();
        buffer.Dispose();

        var readiness = _capture.End(start.Cursor);

        _turn!.Dispose();
        AddLoadEnd(start.Sequence, readiness, roots);
        await _connection.SendAsync(closing).ConfigureAwait(false);

        return readiness;
    }

    // Copies the root of the slot into the buffer, false when the slot holds none. A root that needs a piece the
    // budget refuses leaves the protection of reads, waits in the line of memory for that piece and is copied
    // again: any copy between the start and the end of the capture is a state the child may load
    // (docs/design/milestone-1-engine-contract.md, "Applying what a child receives").
    private async ValueTask<bool> CopyAsync(uint slot, TransferBuffer buffer, CancellationToken closing)
    {
        while (true)
        {
            buffer.Clear();

            try
            {
                return _capture.TryCopy(slot, buffer, closing);
            }
            catch (BudgetRefusedException)
            {
            }

            var bytes = buffer.NextPieceBytes;

            await WaitForPieceAsync(bytes, closing).ConfigureAwait(false);

            try
            {
                buffer.TakeReservedPiece();
            }
            catch
            {
                _writes.Budget.Release(bytes);
                throw;
            }
        }
    }

    // Reserves a piece of the copy buffer, waiting for it in the line of memory. A child sends nothing until
    // LoadEnd, so the connection is watched as at its turn: a child that leaves ends the wait and the connection.
    private Task WaitForPieceAsync(long bytes, CancellationToken closing) => WhileWatchedAsync(_turn!.ReserveMoreAsync(bytes, closing));

    // The stream, until the connection ends: true when the child ended it in order. No Applied is below the sequence the
    // child has applied at the start, R after a load.
    private async Task<bool> StreamAsync(DeliveryCursor cursor, ulong applied)
    {
        // A child that builds its indexes reads nothing, so a send may stand still until it has said that it is Ready.
        if (cursor.Loading)
        {
            _connection.SuspendSendDeadline();
        }

        // Ending stops both tasks. The wait of the sender for more ends with it and with the end of the
        // master (_finishing), which does not stop the sender: it then finishes what it owes the child.
        using var waitEnds = CancellationTokenSource.CreateLinkedTokenSource(_ending.Token, _finishing.Token);
        var sending = DeliverAsync(cursor, waitEnds.Token, _ending.Token);
        var receiving = ReceiveAsync(cursor, applied, _ending.Token);
        var first = await Task.WhenAny(sending, receiving).ConfigureAwait(false);

        // The sender of a master that ends sends Closed, ends its side in order and leaves the receiver to
        // wait for the child's end; any other end of either task ends the other.
        var senderFinished = ReferenceEquals(first, sending) && sending.IsCompletedSuccessfully;

        if (!senderFinished)
        {
            await _ending.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await Task.WhenAll(sending, receiving).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Each task ends by an exception, the one that ended second by the cancellation; what ended
            // the connection is read from the receiver.
        }

        // Linux tells a process of a lost connection once: when the send asks first, the receive reads the end of the stream.
        // After an end in order the send fails there with Shutdown. Windows tells both of a loss.
        var wasLost = !OperatingSystem.IsWindows() && sending.Exception?.InnerException is SocketException { SocketErrorCode: not SocketError.Shutdown };

        // The connection reports the end of the stream as an IOException (FrameConnection.ReceiveAsync): the
        // child ended its side in order. Every other end of the receiver is a reset, a failure, a frame that
        // is not valid or the cancellation.
        return !wasLost && receiving.Exception?.InnerException is IOException;
    }

    // Sends the child every transaction of the tail after its start, as they come, and the replies owed to it
    // (docs/design/milestone-1-engine-contract.md, "A connection on the master"). It collects the frames of
    // transactions that are there already and sends them together, as many as the buffer of the frames to
    // send holds (MakeRoomAsync), so that a small transaction does not cost a send of its own while others
    // wait. At the end of the master, once nothing is left, it sends Closed, ends its sending side and
    // returns. The wait for more ends with waitEnds, the sends with the token.
    private async Task DeliverAsync(DeliveryCursor cursor, CancellationToken waitEnds, CancellationToken cancellationToken)
    {
        // LoadEnd has just been flushed. Thereafter only this loop starts an
        // idle wait, after sending the last frame of every pending message.
        var lastSent = _silenceTime.GetTimestamp();
        var reader = new DeliveryReader(cursor);

        while (true)
        {
            // The finish is read before the tail and the replies: once it is seen, the master publishes nothing more and
            // the reply of every write of the child is recorded (FinishAsync), so the reads after it see all of both. Read
            // after them, what came in between would be missed.
            var finishing = _finishing.IsCancellationRequested;

            (ulong Sequence, long Length)? transaction;
            lock (cursor.Gate)
            {
                transaction = _capture.Tail.HasTransaction(cursor) ? reader.Transaction() : null;
            }

            // The generation the master confirmed or advanced last: delivery waits neither for the store nor for a write.
            var generation = _writes.Coordinator.AdvertisedGeneration;
            if (generation != _generation)
            {
                await MakeRoomAsync(sizeof(long), cancellationToken).ConfigureAwait(false);
                AddGeneration(generation);
            }

            if (transaction is { } next)
            {
                // The replies before the transaction (Delivery.RecordedReplies, "The order that matters").
                await AddRepliesAsync(cancellationToken).ConfigureAwait(false);
                await AddTransactionAsync(reader, cursor, next.Sequence, next.Length, cancellationToken).ConfigureAwait(false);

                continue;
            }

            if (_replies.HasReplies)
            {
                await AddRepliesAsync(cancellationToken).ConfigureAwait(false);

                continue;
            }

            if (finishing)
            {
                await MakeRoomAsync(0, cancellationToken).ConfigureAwait(false);
                AddClosed();
                await _connection.SendAsync(cancellationToken).ConfigureAwait(false);
                _connection.EndSending();

                return;
            }

            // A reply to another child can wake the shared signal. Only an
            // actual send here starts another interval on this connection.
            if (_connection.PendingBytes == 0)
            {
                var remaining = _heartbeatInterval - _silenceTime.GetElapsedTime(lastSent);
                if (remaining > TimeSpan.Zero)
                {
                    await WaitForMoreAsync(cursor, remaining, waitEnds, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _connection.Add(FrameKindEnum.Heartbeat, 0, []);
            }

            await _connection.SendAsync(cancellationToken).ConfigureAwait(false);
            lastSent = _silenceTime.GetTimestamp();
        }
    }

    private void AddGeneration(long generation)
    {
        Span<byte> payload = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(payload, generation);
        _connection.Add(FrameKindEnum.Generation, 0, payload);
        _generation = generation;
    }

    // The frame Closed (docs/design/milestone-1-engine-contract.md, "A connection on the master"): no payload,
    // the correlation id 0. From here on the receiver drops every request, and a reply it recorded too late is not sent.
    private void AddClosed()
    {
        _closed = true;
        _replies.End();
        _connection.Add(FrameKindEnum.Closed, 0, ReadOnlySpan<byte>.Empty);
    }

    // A refusal before registration has no claim to check.
    private void CheckDelivery()
    {
        if (_cursor is { } cursor)
        {
            _capture.Tail.EnsureCanSend(cursor);
        }
    }

    // The entire transaction is visible. Copy one frame per hold so no span
    // survives a wait for a send, a reply, or another publication.
    private async ValueTask AddTransactionAsync(DeliveryReader reader, DeliveryCursor cursor, ulong sequence, long length, CancellationToken cancellationToken)
    {
        var remaining = length;

        while (remaining > 0)
        {
            // A reply has priority between the frames of a transaction (milestone contract, "Replication
            // transport and initial loading"): one recorded now answers a later transaction or none, so
            // it still comes before the transaction of its write.
            if (_replies.HasReplies)
            {
                await AddRepliesAsync(cancellationToken).ConfigureAwait(false);
            }

            // Room for the largest frame the rest can give; the block may give less.
            await MakeRoomAsync((int)Math.Min(remaining, Protocol.MaxDataPayload), cancellationToken).ConfigureAwait(false);

            lock (cursor.Gate)
            {
                if (!reader.HasBytes())
                {
                    throw new InvalidOperationException("The committed transaction ended before its announced length.");
                }

                remaining -= AddFrame(reader, remaining);
                if (remaining == 0)
                {
                    cursor.Sent = sequence;
                }
            }
        }
    }

    // Adds the next frame of a transaction with the bytes given left; returns the bytes it took.
    private int AddFrame(DeliveryReader reader, long remaining)
    {
        var part = reader.Take(Math.Min(remaining, Protocol.MaxDataPayload));

        _connection.Add(FrameKindEnum.Transaction, part.Length == remaining ? Protocol.EndsABody : 0, part);

        return part.Length;
    }

    // Adds every reply recorded, each whole, and sends what waits before a frame that would not fit beside it.
    private async ValueTask AddRepliesAsync(CancellationToken cancellationToken)
    {
        if (_replies.HasReplies && _beforeReplyDrain is { } beforeDrain)
        {
            await beforeDrain(cancellationToken).ConfigureAwait(false);
        }

        // Take only this snapshot. New lock traffic must not postpone a
        // transaction or a write reply already promised to this child.
        var count = _lockReplies.Count;
        for (var index = 0; index < count && _lockReplies.TryTake(out var answer); index++)
        {
            await MakeRoomAsync(LockCodec.MaxReplyBytes, cancellationToken).ConfigureAwait(false);
            LockCodec.AddReply(_connection, answer);
        }

        while (_replies.TryTake(out var reply))
        {
            try
            {
                await AddReplyAsync(reply, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _replies.Release(reply);
            }
        }
    }

    private async ValueTask AddReplyAsync(RecordedReply reply, CancellationToken cancellationToken)
    {
        if (reply.Refusal is null && !reply.StatusId.IsValid && !reply.Replay && reply.Updates.Count == 0)
        {
            await MakeRoomAsync(ResultPayloadSize, cancellationToken).ConfigureAwait(false);
            AddResult(reply);
            return;
        }

        var body = await EncodeReplyAsync(reply, cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < body.FrameCount; index++)
        {
            await MakeRoomAsync(body.FrameLength(index), cancellationToken).ConfigureAwait(false);
            body.AddFrame(_connection, FrameKindEnum.WriteReply, reply.CorrelationId, index);
        }
    }

    // The body of a reply that does not fit one frame of a result: a refusal, or a result with the outcomes
    // of the commands of an update.
    private async ValueTask<OutgoingMessage> EncodeReplyAsync(RecordedReply reply, CancellationToken cancellationToken)
    {
        var body = new OutgoingMessage();
        if (reply.StatusId.IsValid)
        {
            var status = await StatusAsync(reply.StatusId, cancellationToken).ConfigureAwait(false);
            ForwardEncoding.WriteStatus(body, reply.StatusId, status);
        }
        else if (reply.Refusal is { } refusal)
        {
            ForwardEncoding.WriteReply(body, refusal, reply.IndexId);
        }
        else
        {
            ForwardEncoding.WriteReply(body, reply.Result, reply.Updates, reply.Replay);
        }

        body.Complete();
        return body;
    }

    // What the master can say of an operation: Unknown while it still opens and once it is faulted or closed, when it looks
    // nothing up.
    private async ValueTask<LatticeOperationStatus> StatusAsync(LatticeOperationId id, CancellationToken cancellationToken)
    {
        if (_writes.Lifecycle.Read().State == LatticeDatabaseStateEnum.Ready)
        {
            try
            {
                return await _writes.Coordinator.StatusAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (_writes.Lifecycle.Read().HasEnded && !cancellationToken.IsCancellationRequested)
            {
                // It has ended since.
            }
        }

        return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
    }

    // The payload of the reply of a write that succeeded: its announced length and its body.
    private const int ResultPayloadSize = sizeof(ulong) + ForwardEncoding.ResultLength;

    // The reply of a write that succeeded, one frame.
    private void AddResult(in RecordedReply reply)
    {
        Span<byte> payload = stackalloc byte[ResultPayloadSize];

        ForwardEncoding.WriteReply(payload, reply.Result);
        _connection.Add(FrameKindEnum.WriteReply, Protocol.EndsABody, reply.CorrelationId, payload);
    }

    // Sends what is waiting when a frame of the payload length would not fit beside it: the buffer of the
    // frames to send never grows once the connection has its turn, so a full budget does not end it
    // (Replication.FrameConnection).
    private async ValueTask MakeRoomAsync(int payloadLength, CancellationToken cancellationToken)
    {
        if (!_connection.Fits(payloadLength))
        {
            await _connection.SendAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // A single timed wait detaches from the shared signal on timeout or close.
    // Do not leave a separate pending waiter behind on each idle interval.
    private async ValueTask WaitForMoreAsync(DeliveryCursor cursor, TimeSpan remaining, CancellationToken waitEnds,
        CancellationToken cancellationToken)
    {
        try
        {
            // An idle link still needs the next generation before this one closes. A sender whose child holds another
            // generation than the current one, or a due one, tries again a second later.
            var delay = PeerDeadline.TimerDelay(remaining);
            var isAdvertised = _writes.Coordinator.HasAdvertised(_generation);
            var bound = isAdvertised ? WriteCoordinator.GenerationDuration : DueGenerationRetry;
            if (delay > bound)
            {
                delay = bound;
            }

            var more = _capture.Tail.WhenMore(cursor, _replies);

            // Once more after the signal is registered: a rotation that came before it has woken nobody here. A sender
            // that is to try again a second later does so.
            if (isAdvertised && _writes.Coordinator.AdvertisedGeneration != _generation)
            {
                return;
            }

            await more.WaitAsync(delay, _silenceTime, waitEnds).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Recheck work, close and elapsed time before sending a heartbeat.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The master ends: the sender finishes what it owes the child.
        }
    }

    // Receives what the child sends until the connection ends; a frame that is not valid or not a child's ends it, and so
    // does a child that sends no byte for the timeout, or whose request is not whole when the time of its call is up
    // (docs/design/milestone-1-engine-contract.md, "A connection on the master", "Acknowledgements", "Waiting"). A piece
    // of a request the budget cannot hold stops the reading (RequestReceiver.AcceptAsync).
    private async Task ReceiveAsync(DeliveryCursor cursor, ulong applied, CancellationToken cancellationToken)
    {
        var requests = _requests!;

        // Whether the child acknowledged a sequence, the one in applied, that the tail does not have yet.
        var unacknowledged = false;

        // A child that loads gives its first sign of life once it has read LoadEnd. What the sockets still hold of its load
        // then, up to some MiB, has to reach it within the timeout.
        await using var reading = new ReadProgress(_inputs?.ChildSilenceTime ?? TimeProvider.System, _silenceTimeout, cancellationToken,
            beforeDecision: _inputs?.BeforeMasterReceiveDecision);

        while (true)
        {
            ReceivedFrame frame;
            try
            {
                frame = await _connection.ReceiveAsync(reading, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A send that failed first ends this wait, also when the end of the child's stream has arrived by then.
                if (_connection.PeerHasEnded())
                {
                    throw new IOException("The child ended the connection.");
                }

                throw;
            }

            switch (frame.Kind)
            {
                case FrameKindEnum.Applied:
                    var sequence = TransactionFormat.ReadApplied(frame.Payload.Span);

                    if (sequence < applied || sequence > cursor.Sent)
                    {
                        throw NotApplied(sequence);
                    }

                    applied = sequence;
                    unacknowledged = true;
                    break;

                case FrameKindEnum.WriteRequest:
                    Acknowledge(cursor, applied, ref unacknowledged);

                    if (!_closed)
                    {
                        await BeforeReadingOnAsync(cursor, requests.AcceptAsync(frame, reading, cancellationToken, _finishing.Token)).ConfigureAwait(false);
                    }

                    break;

                case FrameKindEnum.LockRequest:
                    Acknowledge(cursor, applied, ref unacknowledged);
                    if (!_closed)
                    {
                        if (requests.InProgress)
                        {
                            throw Protocol.Invalid("A lock request cannot split a forwarded write.");
                        }

                        var request = LockCodec.ReadRequest(frame.Payload.Span);
                        var answer = _locks.AcceptAsync(request, out var credited);
                        var recording = _lockReplies.RecordAsync(answer, credited);
                        if (!credited)
                        {
                            var timeout = PeerDeadline.TimerDelay(_capture.Tail.PeerTimeout);
                            var recorded = recording.WaitAsync(timeout, _capture.Tail.Time, cancellationToken);
                            await BeforeReadingOnAsync(cursor, new ValueTask(recorded)).ConfigureAwait(false);
                        }
                    }

                    break;

                case FrameKindEnum.Heartbeat:
                    // Once Closed is sent the rest of a request is dropped, and it stays unfinished.
                    if (!_closed && requests.InProgress)
                    {
                        throw Protocol.Invalid("A heartbeat cannot split a forwarded write.");
                    }

                    break;

                default:
                    throw Protocol.Invalid($"A child sent a {frame.Kind} frame where an acknowledgement or a request belongs.");
            }

            if (!_connection.HoldsFrame)
            {
                Acknowledge(cursor, applied, ref unacknowledged);
            }

            requests.EndPauseOnceCaughtUp();
        }
    }

    // What the master waits for before it reads the child on. That time does not count against the child, whose Applied may
    // stand unread behind it (DeliveryTail.StopReading).
    private async ValueTask BeforeReadingOnAsync(DeliveryCursor cursor, ValueTask waiting)
    {
        if (waiting.IsCompleted)
        {
            await waiting.ConfigureAwait(false);
            return;
        }

        _capture.Tail.StopReading(cursor);
        try
        {
            await waiting.ConfigureAwait(false);
        }
        finally
        {
            _capture.Tail.ReadOn(cursor);
        }
    }

    private void Acknowledge(DeliveryCursor cursor, ulong applied, ref bool unacknowledged)
    {
        if (!unacknowledged)
        {
            return;
        }

        unacknowledged = false;
        var loaded = cursor.Loading;
        _beforeAcknowledgement?.Invoke(applied);
        if (!_capture.Acknowledge(cursor, applied))
        {
            throw NotApplied(applied);
        }

        if (loaded)
        {
            _connection.ResumeSendDeadline();
        }
    }

    private static LatticeException NotApplied(ulong sequence) =>
        new(LatticeErrorEnum.ValidationFailed, $"A child acknowledged the sequence {sequence}, which it cannot have applied.");

    private void AddLoadEnd(ulong start, ulong readiness, ulong roots)
    {
        Span<byte> payload = stackalloc byte[Protocol.LoadEndPayloadSize];

        _generation = _writes.Coordinator.AdvertisedGeneration;
        new LoadEndBody(start, readiness, roots, _generation).WriteTo(payload);
        _connection.Add(FrameKindEnum.LoadEnd, 0, payload);
    }
}
