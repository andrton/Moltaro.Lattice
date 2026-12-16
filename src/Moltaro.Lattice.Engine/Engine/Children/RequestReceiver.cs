using System.Buffers;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// What a master does with the writes one child forwards: it puts each request together from its frames,
// checks it, and submits it to its write path, in the order the requests arrive and without awaiting one
// before it submits the next (docs/design/write-path.md, "Forwarded writes"). Every frame of the child goes
// through the receiver of its connection (ChildConnection), and so do the requests, one at a time.
// docs/design/milestone-1-engine-contract.md, "The requests of a child on the master", says what is checked,
// how a request is answered and what it charges.
//
// One thread at a time uses a receiver: the task that receives on the connection. The submit holds the lock
// of the writes for as long as one write takes in memory and waits for nothing else: a forwarded write that
// waits for memory does so off this task (docs/design/write-path.md, "Forwarded writes"). A piece of a request
// that the budget cannot hold stops the reading of the connection: the task waits for it in the line of memory
// of the master (LoadTurn.ReservePieceAsync), and holds no lock while it waits.
//
// What it guarantees. Nothing of a request is used before it is checked, and a request that fails a check is
// a defect of the peer: nothing of it is executed, and the connection ends (ValidationFailed). The values of a
// root are not validated again (docs/decisions/replication-and-hosting.md, "Trust between the nodes of one
// database"). The bytes taken for a request grow with the bytes received, never with the length announced. A
// request received whole is a submitted write: it runs although the connection ends. Its pieces are charged
// as docs/design/storage-and-maintenance.md, "The memory budget", says, and their charge passes to its record
// (Writes.ForwardedOrigin), which releases it when the write ends; its estimate is computed here and reserved
// by the write path at its first try. A body longer than the budget can hold is refused with WriteRejected
// and Memory as its reply, and a request whose piece did not come within its deadline is refused Unavailable,
// not executed, or each as the write path would refuse it when the master is Closed or Faulted (Refuse); the
// connection goes on.
internal sealed class RequestReceiver : IDisposable
{
    private readonly ForwardedWrites _writes;

    private readonly RecordedReplies _replies;

    private readonly MessageAssembler _requests;

    // The checker of received roots: its own buffer, used by this task alone, and never to place a root, which
    // only the write path does under the lock of the writes (Writes.WriteExecutor).
    private readonly BlockImport _import;

    // The place of the connection in the line of memory of the master, where a piece waits.
    private readonly LoadTurn _line;

    // What the tests of the engine observe after each frame (EngineTestInputs.ObserveMasterRequestFrame).
    private readonly Action<RequestReceiver>? _observeFrame;

    // The connection the requests arrive on, watched while a piece waits, and the master's own SlowPeerTimeout,
    // half of which bounds a pause of its reading.
    private readonly FrameConnection _connection;

    private readonly TimeSpan _peerTimeout;

    // The correlation id of the last request of the connection, and when its first frame arrived on the
    // operation clock (Writes.ForwardedDeadline).
    private ulong _lastId;

    private long _arrival;

    // The pause of the reading: when its first piece began to wait on the operation clock, null while the reading
    // does not pause, and how far the stream of the child had arrived when its last wait ended. A frame that begins
    // before that point arrived during the pause.
    private long? _pausedSince;

    private long _pauseEnds;

    // Takes the import, which the receiver disposes.
    public RequestReceiver(ForwardedWrites writes, BlockImport import, RecordedReplies replies, LoadTurn line,
        FrameConnection connection, TimeSpan peerTimeout, Action<RequestReceiver>? observeFrame = null)
    {
        _writes = writes;
        _import = import;
        _replies = replies;
        _line = line;
        _connection = connection;
        _peerTimeout = peerTimeout;
        _observeFrame = observeFrame;
        _requests = new MessageAssembler(writes.Budget);
    }

    // Adds the pieces of the request being received and the arrays of the import.
    public void ReportHeld(List<HeldArray> held)
    {
        _requests.ReportHeld(held);
        _import.ReportHeld(held);
    }

    // At the end of the connection: the request in progress and the import are let go of.
    public void Dispose()
    {
        _requests.Reset();
        _import.Dispose();
    }

    // Takes one WriteRequest frame (docs/design/milestone-1-engine-contract.md, "The requests of a child on the
    // master"). A piece the budget cannot hold is waited for before the next frame is read, until its bound
    // (WaitForPieceAsync) or the close of the master (finishing), which give the request up; a status request or a
    // single delete received whole in that frame is read in place instead. ValidationFailed for a request that is not
    // valid; OperationCanceledException once the connection ends (ending) or the child departs while a piece waits.
    public async ValueTask AcceptAsync(ReceivedFrame frame, CancellationToken ending, CancellationToken finishing)
    {
        // The pause ends once what arrived during it is read.
        if (_pausedSince is not null && _connection.FrameStart >= _pauseEnds)
        {
            _pausedSince = null;
        }

        var begins = !_requests.InProgress;
        if (begins)
        {
            if (frame.CorrelationId != _lastId + 1)
            {
                throw Protocol.Invalid($"A forwarded write has the correlation id {frame.CorrelationId}, where {_lastId + 1} comes next.");
            }

            // A request that arrived during a pause counts its arrival from the start of the pause.
            _lastId = frame.CorrelationId;
            _arrival = _pausedSince ?? _writes.OperationTime.GetTimestamp();
        }

        var memoryLimit = _writes.MemoryLimit;

        var pieceBytes = _requests.PieceBytesOf(frame, memoryLimit, out var whole);
        var reserved = pieceBytes;
        var gaveUp = false;
        if (pieceBytes != 0 && !_writes.Budget.TryReserve(pieceBytes))
        {
            reserved = 0;
            if (!ReadsInPlace(whole))
            {
                // The head of the request is in the first frame, or among the pieces taken before this one.
                var received = begins ? new ReadOnlySequence<byte>(frame.Payload[sizeof(ulong)..]) : _requests.Received;

                gaveUp = !await WaitForPieceAsync(pieceBytes, TimeLeftIn(received), ending, finishing).ConfigureAwait(false);
                reserved = gaveUp ? 0 : pieceBytes;
            }
        }

        var step = _requests.Accept(frame, memoryLimit, reserved, out var correlationId, out var body);
        _observeFrame?.Invoke(this);
        if (gaveUp)
        {
            Refuse(correlationId, ForwardedOrigin.DeadlinePassed());
            return;
        }

        switch (step)
        {
            case MessageStepEnum.Refused:
                Refuse(correlationId, new LatticeException(
                    LatticeErrorEnum.WriteRejected,
                    $"The forwarded write takes more bytes than the memory budget of the master, {memoryLimit} bytes, can hold.")
                {
                    Limit = LatticeLimitEnum.Memory,
                });
                break;

            case MessageStepEnum.Whole:
                var charged = _requests.TakeCharge();
                try
                {
                    Submit(correlationId, body, ref charged);
                }
                finally
                {
                    // A request that did not reach its record, refused or not valid, keeps no charge.
                    _writes.Budget.Release(charged);
                }

                break;
        }
    }

    // Whether a request received whole in the frame whose piece the budget refused needs no piece: a status
    // request, or a single delete, of whose body nothing is kept once it is submitted. Whole is empty for a frame
    // that is not the whole request.
    private static bool ReadsInPlace(ReadOnlySequence<byte> body)
    {
        if (body.IsEmpty)
        {
            return false;
        }

        var reader = new SequenceReader<byte>(body);
        var head = ForwardEncoding.ReadRequestHead(ref reader);

        return head.Status || (!ForwardEncoding.IsBatch(reader) && ForwardEncoding.ReadMemberHead(ref reader).Kind == WriteKindEnum.Delete);
    }

    // The time the call of a request had left, from the part of its body received; zero while that part does not
    // hold the head, which a child always sends in the first frame, so that a piece of such a request does not wait.
    private static TimeSpan TimeLeftIn(ReadOnlySequence<byte> received) =>
        received.Length < ForwardEncoding.IdLength + ForwardEncoding.TimeLeftLength ? TimeSpan.Zero : ForwardEncoding.ReadTimeLeft(received);

    // Waits in the line of memory for the bytes of a piece, once the write path has freed what is retired, while
    // the reading of the connection pauses: true once they are reserved, false at the bound of the wait or at the
    // close of the master. The bound is half of the time the call had left from the arrival of its request, or half
    // of the master's SlowPeerTimeout from the start of the pause, whichever comes first, so that the master never
    // ends the connection of a child for a pause it made (docs/design/milestone-1-engine-contract.md, "The requests
    // of a child on the master"). OperationCanceledException once the connection ends or the child departs.
    private async Task<bool> WaitForPieceAsync(long bytes, TimeSpan timeLeft, CancellationToken ending, CancellationToken finishing)
    {
        var time = _writes.OperationTime;
        _pausedSince ??= time.GetTimestamp();

        var bound = new ForwardedDeadline(_arrival, timeLeft);
        var pause = new ForwardedDeadline(_pausedSince.Value, _peerTimeout);
        if (pause.Left(time) < bound.Left(time))
        {
            bound = pause;
        }

        using var departed = new CancellationTokenSource();
        // Ends what runs beside the wait: the wait for the reads that hold retired memory and the watch.
        using var watching = new CancellationTokenSource();
        _writes.Coordinator.FreeRetired(watching.Token);
        var watch = WatchAsync(departed, watching.Token);
        var reserved = false;

        try
        {
            try
            {
                // Armed right before the piece joins the line, which an armed deadline then shows.
                using var deadline = bound.Arm(time);
                using var ends = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ending, finishing, departed.Token);
                await _line.ReservePieceAsync(bytes, bound, time, ends.Token).ConfigureAwait(false);
                reserved = true;
            }
            catch (Exception exception) when ((exception is OperationCanceledException or TimeoutException) && !ending.IsCancellationRequested && !departed.IsCancellationRequested)
            {
                // The bound passed or the master closes: the request is given up.
            }
            finally
            {
                await watching.CancelAsync().ConfigureAwait(false);
                await watch.ConfigureAwait(false);
            }

            // A reset of the connection may dispose its socket before it ends the reading.
            _pauseEnds = _connection.ArrivedBytes;
        }
        catch when (reserved)
        {
            // Nothing takes the piece now: its bytes go back.
            _writes.Budget.Release(bytes);
            throw;
        }

        return reserved;
    }

    // While a piece waits, the connection is watched: what the child sends meanwhile is received into the room of
    // its buffer, unread, and the end of the child's stream or a reset of the connection cancels departed. An end
    // behind more than that room holds is found once the reading goes on, at the bound of the wait at the latest.
    private async Task WatchAsync(CancellationTokenSource departed, CancellationToken stop)
    {
        try
        {
            if (!await _connection.ReceiveAheadAsync(stop).ConfigureAwait(false))
            {
                await _connection.WaitForPeerAsync(stop).ConfigureAwait(false);

                if (_connection.HoldsUnreceived)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            // A reset: the child has gone.
        }

        await departed.CancelAsync().ConfigureAwait(false);
    }

    // Checks the request and submits it (docs/design/milestone-1-engine-contract.md, "The requests of a child
    // on the master"). The charge given passes to the record of the write, and is 0 then.
    private void Submit(ulong correlationId, ReadOnlySequence<byte> body, ref long charged)
    {
        var reader = new SequenceReader<byte>(body);

        var (id, timeLeft, minimum, status) = ForwardEncoding.ReadRequestHead(ref reader);
        if (status)
        {
            _replies.Observe(correlationId, id);
            return;
        }

        var fingerprint = RequestEncoding.Fingerprint(_writes.Coordinator.SchemaFingerprint, reader.UnreadSequence);
        var operation = new OperationIdentity(id, fingerprint);
        var deadline = new ForwardedDeadline(_arrival, timeLeft);
        if (ForwardEncoding.IsBatch(reader))
        {
            SubmitBatch(correlationId, operation, deadline, minimum, ref reader, ref charged);

            return;
        }

        var request = ForwardEncoding.ReadMemberHead(ref reader);
        var table = TableOf(request.TypeId);
        var key = RequestEncoding.ReadKey(table, request.Kind, ref reader);
        var update = UpdateOf(table, request.Kind, ref reader);

        var estimate = BatchInputCharge.WriteBytes(InputBytes(table, key, update));
        var root = update is null ? RootOf(table, request, key, ref reader) : default;

        ForwardEncoding.ExpectEnd(reader);

        var origin = new ForwardedOrigin(_replies, correlationId, root, _writes.Budget, charged, estimate, operation, deadline);
        charged = 0;
        _writes.Coordinator.Forward(table, request.Kind, key, origin, request.ExpectedRevision, SessionOf(minimum), update);
    }

    // The decoded key and commands live beside the encoded body until the write ends.
    private static long InputBytes(EntityTable table, in EntityKey key, UpdateInput? update)
    {
        var commands = update is null ? 0 : UpdateCommands.Length(table.Layout.Structure, update.Commands);
        return checked(commands + key.CompositeBytes());
    }

    // The reply of a request the budget of the master cannot hold. That refusal is the lowest condition of
    // the request (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance"), so it is read
    // first and the word after it: a master that is Closed or Faulted answers as its write path would, the
    // barrier of the close or the fault (Writes.ForwardedOrigin.RefusalOf), and the closed charge of the
    // budget never decides the outcome alone.
    private void Refuse(ulong correlationId, LatticeException memory)
    {
        var state = _writes.Lifecycle.Read();

        _replies.Refuse(correlationId, state.RefusesReads ? ForwardedOrigin.RefusalOf(state.ReadRefusal()) : memory, indexId: null);
    }

    // Checks a write batch, every member and the batch as a whole, and submits it as one write (see the
    // class). The members' roots are slices of the body of the request.
    private void SubmitBatch(ulong correlationId, OperationIdentity operation, ForwardedDeadline deadline, LatticePosition? minimumPosition,
        ref SequenceReader<byte> reader, ref long charged)
    {
        var count = ForwardEncoding.ReadBatchHead(ref reader);

        // The estimate of a batch of that many members, and the composite keys and encoded commands of each.
        var estimate = BatchInputCharge.UnitBytes(count);
        var members = new BatchMember[count];
        var keys = new BatchEntities(count);
        var commands = 0L;

        for (var place = 0; place < count; place++)
        {
            var member = ForwardEncoding.ReadMemberHead(ref reader);
            var table = TableOf(member.TypeId);
            var key = RequestEncoding.ReadKey(table, member.Kind, ref reader);
            var update = UpdateOf(table, member.Kind, ref reader);
            estimate = checked(estimate + InputBytes(table, key, update));

            var root = update is null ? RootOf(table, member, key, ref reader) : default;

            commands += update?.Commands.Length ?? 0;
            if (commands > int.MaxValue)
            {
                throw Protocol.Invalid("A forwarded write batch carries too many update commands.");
            }

            if (!keys.Add((table, key)))
            {
                throw Protocol.Invalid($"A forwarded write batch names {table.EntityType.Name} '{key}' in two members.");
            }

            members[place] = new BatchMember(member.Kind, table, key, member.ExpectedRevision, root, update);
        }

        ForwardEncoding.ExpectEnd(reader);

        var origin = new ForwardedOrigin(_replies, correlationId, default, _writes.Budget, charged, estimate, operation, deadline);
        charged = 0;
        _writes.Coordinator.Forward(members, keys, origin, SessionOf(minimumPosition));
    }

    private static UpdateInput? UpdateOf(EntityTable table, WriteKindEnum kind, ref SequenceReader<byte> reader)
    {
        if (kind != WriteKindEnum.Update)
        {
            return null;
        }

        var commands = new SequenceReader<byte>(ForwardEncoding.ReadRoot(ref reader));
        return new UpdateInput(UpdateCommands.ReadRequest(table.Layout, ref commands), new UpdateOutcome());
    }

    // The table of an entity type the master stores.
    private EntityTable TableOf(uint typeId) =>
        _writes.Tables.TryGetStored(typeId, out var table)
            ? table
            : throw Protocol.Invalid($"A forwarded write names the entity type {typeId}, which the master does not store.");

    // The root of the write after its key, checked; empty for a delete, which has none.
    private ReadOnlySequence<byte> RootOf(EntityTable table, in ForwardedWrite write, in EntityKey key, ref SequenceReader<byte> reader) =>
        write.Kind == WriteKindEnum.Delete ? ReadOnlySequence<byte>.Empty : CheckRoot(table, write.TypeId, key, ForwardEncoding.ReadRoot(ref reader));

    // The session a forwarded write is ordered after, of the position the child gave; none when it gave none.
    private static LatticeSession? SessionOf(LatticePosition? minimumPosition) =>
        minimumPosition is { } position ? new LatticeSession(position) : null;

    // The root of an insert, a replace or an upsert, with its envelope: its type id is the one of the
    // request, its last mutation is 0, and the rest passes the check of a received root and holds the key
    // of the request. Returns the rest, which the write path places.
    private ReadOnlySequence<byte> CheckRoot(EntityTable table, uint typeId, in EntityKey key, ReadOnlySequence<byte> root)
    {
        var reader = new SequenceReader<byte>(root);

        if (!RootEnvelope.TryRead(ref reader, out var rootTypeId, out var lastMutation, out _))
        {
            throw Protocol.Invalid("The root of a forwarded write ends before its type id and its last mutation.");
        }

        if (rootTypeId != typeId || lastMutation != 0)
        {
            throw Protocol.Invalid("The root of a forwarded write names another entity type than the write, or a last mutation that is not 0.");
        }

        var rest = reader.UnreadSequence;
        var received = _import.Check(ref reader, table.Layout);

        if (!HoldsKey(table, received, key))
        {
            throw Protocol.Invalid($"The root of a forwarded write of {table.EntityType.Name} does not hold the key '{key}' of the write.");
        }

        return rest;
    }

    // Whether the checked root holds the key: the same integer or Guid, or the same text code unit for code
    // unit.
    private bool HoldsKey(EntityTable table, in ReceivedRoot received, in EntityKey key)
    {
        switch (table.Keys.KeyKind)
        {
            case KeyKindEnum.Text:
                return string.Equals(_import.TextKey(received, table.Keys.Field), key.Text, StringComparison.Ordinal);
            case KeyKindEnum.Composite:
                var fields = table.EntityType.PrimaryKey;
                for (var index = 0; index < fields.Count; index++)
                {
                    // The request and root were encoded from the very same values.
                    // Even equivalent spellings must match here code unit for code unit.
                    if (!_import.KeyPart(received, fields[index]).SameValue(key.Composite.Part(index)))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return table.Keys.KeysEqual(table.Keys.ReadFixedKey(_import.FixedKeyBytes(received)), key);
        }
    }
}
