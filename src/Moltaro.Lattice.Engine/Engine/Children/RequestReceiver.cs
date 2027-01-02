using System.Buffers;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// What a master does with the writes one child forwards: it puts each request together from its frames, checks it
// and submits it to its write path, in the order the requests arrive (docs/design/write-path.md, "Forwarded
// writes"). Only the task that receives on the connection uses it, and it holds no lock while a piece or a charge
// waits for memory. docs/design/milestone-1-engine-contract.md, "The requests of a child on the master", says what is
// checked, how a request is answered and what it charges.
internal sealed class RequestReceiver : IDisposable
{
    private readonly ForwardedWrites _writes;

    private readonly RecordedReplies _replies;

    private readonly MessageAssembler _requests;
    private readonly ConnectionHoldings _holdings;
    private readonly Action _reset;
    private readonly EngineTestInputs? _inputs;

    public bool InProgress => _requests.InProgress;

    // The checker of received roots: its own buffer, used by this task alone, and never to place a root, which
    // only the write path does under the lock of the writes (Writes.WriteExecutor).
    private readonly BlockImport _import;

    // The place of the connection in the line of memory of the master, where a piece waits.
    private readonly LoadTurn _line;

    // What the tests of the engine observe after each frame (EngineTestInputs.ObserveMasterRequestFrame).
    private readonly Action<RequestReceiver>? _observeFrame;

    // The connection the requests arrive on, watched while a request waits, and the master's own SlowPeerTimeout,
    // half of which bounds that wait.
    private readonly FrameConnection _connection;

    private readonly TimeSpan _peerTimeout;

    // The pause of the reading, on the operation clock: from its first wait, for a piece or for uncharged replies, until
    // the reading has caught up with the child (EndPauseOnceCaughtUp).
    private readonly ReadingPause _pause;

    // The correlation id of the last request of the connection, and when its first frame arrived on the
    // operation clock (Writes.ForwardedDeadline).
    private ulong _lastId;

    private long _arrival;

    // The time its call had left when the child took it, from its head.
    private TimeSpan _timeLeft;

    // What the request being submitted holds of the budget: its pieces and its registration, the charge of the count
    // of a batch and its decoded commands (TryChargeAsync). Its record takes it, and it is 0 then. A 0 is written only
    // once the budget has the bytes back or the write is registered, for the reader on another thread (HoldsRequest).
    private long _charged;

    // Takes the import, which the receiver disposes.
    public RequestReceiver(ForwardedWrites writes, BlockImport import, RecordedReplies replies, LoadTurn line,
        FrameConnection connection, ReadingPause pause, TimeSpan peerTimeout, ConnectionHoldings holdings, Action reset, EngineTestInputs? inputs)
    {
        _writes = writes;
        _import = import;
        _replies = replies;
        _line = line;
        _connection = connection;
        _pause = pause;
        _peerTimeout = peerTimeout;
        _observeFrame = inputs?.ObserveMasterRequestFrame;
        _holdings = holdings;
        _reset = reset;
        _inputs = inputs;
        _requests = new MessageAssembler(writes.Budget);
    }

    // For the tests of the engine: whether a whole request that is not registered is still charged. Its reply can be at
    // the child by then.
    public bool HoldsRequest => Volatile.Read(ref _charged) != 0;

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
    // master"). A request behind an uncharged reply, and a piece the budget cannot hold, are waited for before the next
    // frame is read, until their bound (WaitWithinBoundAsync) or the end of the master (finishing), which give the
    // request up; a status request or a single delete received whole in that frame needs no piece and is read in place.
    // A request that is not whole when the time of its call is up ends the reading, whatever the master did with it
    // meanwhile. ValidationFailed for a request that is not valid; OperationCanceledException once the connection ends
    // (ending) or the child departs during such a wait.
    public async ValueTask AcceptAsync(ReceivedFrame frame, ReadProgress reading, CancellationToken ending, CancellationToken finishing)
    {
        var gaveUp = false;
        var begins = !_requests.InProgress;
        if (begins)
        {
            if (frame.CorrelationId != _lastId + 1)
            {
                throw Protocol.Invalid($"A forwarded write has the correlation id {frame.CorrelationId}, where {_lastId + 1} comes next.");
            }

            _timeLeft = TimeLeftIn(frame);
            if (!frame.EndsABody)
            {
                reading.EndAfter(_timeLeft);
            }

            // A request that arrived during a pause counts its arrival from the start of the pause.
            _lastId = frame.CorrelationId;
            _arrival = _pause.Since ?? _writes.OperationTime.GetTimestamp();

            // Only its first frame waits: until its last one the request owes nothing itself, and one given up here takes
            // nothing more.
            if (_replies.OwesUncharged)
            {
                gaveUp = !await WaitForUnchargedRepliesAsync(frame, ending, finishing).ConfigureAwait(false);
            }
        }

        var memoryLimit = _writes.MemoryLimit;

        var pieceBytes = _requests.PieceBytesOf(frame, memoryLimit, out var whole);
        // A complete write also keeps one registration until settlement. Charge
        // it with the last piece, without changing the cost of partial messages.
        if (pieceBytes != 0 && frame.EndsABody)
        {
            pieceBytes += LockBudget.RegistrationBytes;
        }

        var reserved = gaveUp ? 0 : pieceBytes;
        if (reserved != 0 && !_writes.Budget.TryReserve(reserved))
        {
            reserved = 0;
            if (!ReadsInPlace(whole))
            {
                gaveUp = !await WaitForPieceAsync(pieceBytes, _timeLeft, ending, finishing).ConfigureAwait(false);
                reserved = gaveUp ? 0 : pieceBytes;
            }
        }

        var step = _requests.Accept(frame, memoryLimit, reserved, gaveUp, out var correlationId, out var body);
        if (!begins && frame.EndsABody)
        {
            reading.EndAfter(null);
        }

        _observeFrame?.Invoke(this);
        if (gaveUp)
        {
            Refuse(correlationId, ForwardedOrigin.DeadlinePassed());
        }
        else if (step == MessageStepEnum.Refused)
        {
            Refuse(correlationId, TooLarge(memoryLimit));
        }
        else if (step == MessageStepEnum.Whole)
        {
            _charged = _requests.TakeCharge();
            try
            {
                await SubmitAsync(correlationId, body, ending, finishing).ConfigureAwait(false);
            }
            finally
            {
                // A request that did not reach its record, refused or not valid, keeps no charge.
                _writes.Budget.Release(_charged);
                Volatile.Write(ref _charged, 0);
            }
        }
    }

    // Before the next frame is read: the pause ends once that frame has to be waited for, so that all that arrived during
    // the pause has been read. How many bytes the system holds is not asked: Windows was seen to say none while some waited.
    public void EndPauseOnceCaughtUp()
    {
        if (_pause.Since is not null && !_connection.HoldsFrame && !_connection.HoldsUnreceived)
        {
            _pause.End();
        }
    }

    // The master owes a reply the budget holds nothing for. The request of this first frame waits within its bound until
    // the one that is still executed without a charge for its reply has its outcome, so that what the child sent behind
    // it, an Applied among it, is read in time, unless the master holds its answer in memory; false when it gives the
    // request up. An uncharged reply already recorded is waited for in any case, until the sender has taken it or the
    // connection ends (ending), which the pause itself can do (Replication.ReadingPause). So at most two are owed: one
    // of a request in execution, one of a refusal or of an answer from memory.
    private async Task<bool> WaitForUnchargedRepliesAsync(ReceivedFrame frame, CancellationToken ending, CancellationToken finishing)
    {
        var answered = _replies.WhenAnswered();
        var inTime = answered.IsCompleted || AnsweredFromMemory(BodyIn(frame)) ||
            await WaitWithinBoundAsync((_, token) => answered.WaitAsync(token), _timeLeft, ending, finishing).ConfigureAwait(false);

        var sent = _replies.WhenSent();
        if (!sent.IsCompleted)
        {
            _pause.Begin(_writes.OperationTime.GetTimestamp());
            await sent.WaitAsync(ending).ConfigureAwait(false);
        }

        return inTime;
    }

    // Whether the master answers the request from memory, without a wait (Writes.WriteCoordinator.AnswersFromMemory).
    // The answer comes later, on the ordinary path. A receipt that holds an outcome ends only as expired, which is
    // answered at once too; a request admitted after all is any forwarded write, which waits for memory off this task,
    // within its deadline (Writes.ForwardedDeadline).
    private bool AnsweredFromMemory(ReadOnlySequence<byte> received)
    {
        var reader = new SequenceReader<byte>(received);
        var (id, _, status) = ForwardEncoding.ReadRequestHead(ref reader);

        return _writes.Coordinator.AnswersFromMemory(id, status);
    }

    // The part of the body of a request in its first frame, after the length the frame announces.
    private static ReadOnlySequence<byte> BodyIn(ReceivedFrame frame) => new(frame.Payload[sizeof(ulong)..]);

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

    // The time the call of a request had left, from its first frame. A child sends the head in one piece: a frame that
    // does not hold it does not say how long the master may wait for the rest.
    private static TimeSpan TimeLeftIn(ReceivedFrame frame)
    {
        const int FirstPart = sizeof(ulong) + ForwardEncoding.IdLength + ForwardEncoding.TimeLeftLength;
        if (frame.Payload.Length < FirstPart)
        {
            throw Protocol.Invalid($"The first frame of a request has {frame.Payload.Length} bytes, fewer than its head takes.");
        }

        return ForwardEncoding.ReadTimeLeft(BodyIn(frame));
    }

    // Waits in the line of memory for the bytes of a piece while the reading pauses: true once they are reserved,
    // otherwise as WaitWithinBoundAsync.
    private async Task<bool> WaitForPieceAsync(long bytes, TimeSpan timeLeft, CancellationToken ending, CancellationToken finishing)
    {
        // Ends the wait for the reads that hold retired memory.
        using var waiting = new CancellationTokenSource();
        _writes.Coordinator.FreeRetired(waiting.Token);
        var reserved = false;

        try
        {
            return await WaitWithinBoundAsync(ReserveAsync, timeLeft, ending, finishing).ConfigureAwait(false);
        }
        catch when (reserved)
        {
            // Nothing takes the piece now: its bytes go back.
            _writes.Budget.Release(bytes);
            throw;
        }
        finally
        {
            await waiting.CancelAsync().ConfigureAwait(false);
        }

        async Task ReserveAsync(ForwardedDeadline bound, CancellationToken token)
        {
            await _line.ReservePieceAsync(bytes, bound, _writes.OperationTime, token).ConfigureAwait(false);
            reserved = true;
        }
    }

    // The one wait of a request while the reading pauses, for a piece or for the outcome of the request before it: true
    // once the wait given has ended, false at the end of the master or at the bound
    // (docs/design/milestone-1-engine-contract.md, "A pause of the reading"). OperationCanceledException once the
    // connection ends or the child departs.
    private async Task<bool> WaitWithinBoundAsync(Func<ForwardedDeadline, CancellationToken, Task> wait, TimeSpan timeLeft,
        CancellationToken ending, CancellationToken finishing)
    {
        var time = _writes.OperationTime;
        var since = _pause.Since ?? time.GetTimestamp();

        var bound = new ForwardedDeadline(_arrival, timeLeft);
        var pause = new ForwardedDeadline(since, _peerTimeout);
        if (pause.Left(time) < bound.Left(time))
        {
            bound = pause;
        }

        using var departed = new CancellationTokenSource();
        using var watching = new CancellationTokenSource();
        var watch = WatchAsync(departed, watching.Token);
        var inTime = false;

        try
        {
            // Armed right before the wait begins: an armed deadline shows that a piece is about to join the line of
            // memory, not that it has.
            using var deadline = bound.Arm(time);
            _pause.Begin(since);
            using var ends = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ending, finishing, departed.Token);
            await wait(bound, ends.Token).ConfigureAwait(false);
            inTime = true;
        }
        catch (Exception exception) when ((exception is OperationCanceledException or TimeoutException) && !ending.IsCancellationRequested && !departed.IsCancellationRequested)
        {
            // The bound passed or the master ends: the request is given up.
        }
        finally
        {
            await watching.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }

        // A reset the watch met as the wait ended: Linux does not tell the next receive of it.
        departed.Token.ThrowIfCancellationRequested();

        return inTime;
    }

    // During such a wait the connection is watched: what the child sends meanwhile is received into the room of
    // its buffer, unread, and the end of the child's stream or a reset of the connection cancels departed. A child that
    // has filled the room is there: an end or a reset behind that is found once the reading goes on, at the bound of
    // the wait at the latest.
    private async Task WatchAsync(CancellationTokenSource departed, CancellationToken stop)
    {
        try
        {
            if (!await _connection.ReceiveAheadAsync(stop).ConfigureAwait(false))
            {
                return;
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
    // on the master"). The count a batch announces is charged right after its head, and the decoded commands
    // before the request registers (TryChargeAsync); the record of the write takes the charge (_charged).
    private async ValueTask SubmitAsync(ulong correlationId, ReadOnlySequence<byte> body, CancellationToken ending, CancellationToken finishing)
    {
        var (id, timeLeft, status, write) = ReadHead(body);
        if (status)
        {
            _replies.Observe(correlationId, id);
            return;
        }

        var operation = new OperationIdentity(id, RequestEncoding.Fingerprint(_writes.Coordinator.SchemaFingerprint, write));
        var deadline = new ForwardedDeadline(_arrival, timeLeft);
        if (BatchCount(ref write) is { } count)
        {
            if (!await TryChargeAsync(correlationId, BatchInputCharge.UnitBytes(count), timeLeft, ending, finishing).ConfigureAwait(false))
            {
                return;
            }

            var (members, keys, estimate, decoded, commands) = ReadMembers(count, write);
            if (!await TryChargeAsync(correlationId, decoded, timeLeft, ending, finishing).ConfigureAwait(false))
            {
                return;
            }

            if (Register(correlationId, commands, default, estimate, operation, deadline) is { } batch)
            {
                _writes.Coordinator.Forward(members, keys, batch);
            }

            return;
        }

        var single = ReadWrite(write);
        if (!await TryChargeAsync(correlationId, DecodedBytes(single.Update), timeLeft, ending, finishing).ConfigureAwait(false))
        {
            return;
        }

        var updated = single.Update?.Commands.Length ?? 0;
        if (Register(correlationId, updated, single.Root, single.Estimate, operation, deadline) is { } origin)
        {
            _writes.Coordinator.Forward(single.Table, single.Head.Kind, single.Key, origin, single.Head.Expected, single.Update);
        }
    }

    // The head of a request, and the write after it, which its fingerprint covers.
    private static (LatticeOperationId Id, TimeSpan TimeLeft, bool Status, ReadOnlySequence<byte> Write) ReadHead(ReadOnlySequence<byte> body)
    {
        var reader = new SequenceReader<byte>(body);
        var (id, timeLeft, status) = ForwardEncoding.ReadRequestHead(ref reader);

        return (id, timeLeft, status, reader.UnreadSequence);
    }

    // The count of members a batch announces, the write then standing at its first member; null for a single write.
    private static int? BatchCount(ref ReadOnlySequence<byte> write)
    {
        var reader = new SequenceReader<byte>(write);
        if (!ForwardEncoding.IsBatch(reader))
        {
            return null;
        }

        var count = ForwardEncoding.ReadBatchHead(ref reader);
        write = reader.UnreadSequence;

        return count;
    }

    // A single write, checked: its estimate is a write unit of one member with its composite key and its encoded
    // commands.
    private (ForwardedWrite Head, EntityTable Table, EntityKey Key, UpdateInput? Update, ReadOnlySequence<byte> Root, long Estimate) ReadWrite(
        ReadOnlySequence<byte> write)
    {
        var reader = new SequenceReader<byte>(write);
        var head = ForwardEncoding.ReadMemberHead(ref reader);
        var table = TableOf(head.TypeId);
        var key = RequestEncoding.ReadKey(table, head.Kind, ref reader);
        var update = UpdateOf(table, head.Kind, ref reader);

        var estimate = BatchInputCharge.WriteBytes(InputBytes(table, key, update));
        var root = update is null ? RootOf(table, head, key, ref reader) : default;

        ForwardEncoding.ExpectEnd(reader);

        return (head, table, key, update, root, estimate);
    }

    // The members of a write batch after its head, every member and the batch as a whole checked (see the class), the
    // roots slices of the body of the request. The estimate holds the composite keys and encoded commands of each: the
    // charge of the count was taken at the head.
    private (BatchMember[] Members, BatchEntities Keys, long Estimate, long Decoded, int Commands) ReadMembers(int count, ReadOnlySequence<byte> write)
    {
        var reader = new SequenceReader<byte>(write);
        var members = new BatchMember[count];
        var keys = new BatchEntities(count);
        var estimate = 0L;
        var decoded = 0L;
        var commands = 0L;

        for (var place = 0; place < count; place++)
        {
            var member = ForwardEncoding.ReadMemberHead(ref reader);
            var table = TableOf(member.TypeId);
            var key = RequestEncoding.ReadKey(table, member.Kind, ref reader);
            var update = UpdateOf(table, member.Kind, ref reader);
            estimate = checked(estimate + InputBytes(table, key, update));
            decoded = checked(decoded + DecodedBytes(update));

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

            members[place] = new BatchMember(member.Kind, table, key, member.Expected, root, update);
        }

        ForwardEncoding.ExpectEnd(reader);

        return (members, keys, estimate, decoded, (int)commands);
    }

    // Takes bytes more for the request being submitted (_charged), by the rule of a write: a request is refused for
    // memory only when it does not fit beside the stored data (docs/design/write-path.md, "The refusal"). At once if
    // they fit, or once what is retired and no read can reach is freed; while writes in flight or reads of retired
    // memory hold memory that will be released, they wait for it in the line of memory as a piece does. Otherwise,
    // and at once when the request can never fit in MemoryLimit, the request is refused with Memory. False then.
    private async ValueTask<bool> TryChargeAsync(ulong correlationId, long bytes, TimeSpan timeLeft, CancellationToken ending,
        CancellationToken finishing)
    {
        // A write with no update has nothing decoded to charge.
        if (bytes == 0)
        {
            return true;
        }

        var budget = _writes.Budget;
        if (budget.TryReserve(bytes))
        {
            _charged += bytes;
            return true;
        }

        if (_charged + bytes > _writes.MemoryLimit)
        {
            Refuse(correlationId, TooLarge(_writes.MemoryLimit));
            return false;
        }

        _writes.Coordinator.FreeRetired();
        if (budget.TryReserve(bytes))
        {
            _charged += bytes;
            return true;
        }

        if (!_writes.Coordinator.ReleasesMemory())
        {
            Refuse(correlationId, WriteRejection.Of(LatticeLimitEnum.Memory));
            return false;
        }

        if (!await WaitForPieceAsync(bytes, timeLeft, ending, finishing).ConfigureAwait(false))
        {
            Refuse(correlationId, ForwardedOrigin.DeadlinePassed());
            return false;
        }

        _charged += bytes;
        return true;
    }

    private static LatticeException TooLarge(long memoryLimit) => new(
        LatticeErrorEnum.WriteRejected,
        $"The forwarded write takes more bytes than the memory budget of the master, {memoryLimit} bytes, can hold.")
    {
        Limit = LatticeLimitEnum.Memory,
    };

    // Null once the connection takes no more writes (ChildConnection.FinishAsync) or has ended: the request has no reply
    // then. The count is of the commands of its updates, whose outcomes the reply carries.
    private ForwardedOrigin? Register(ulong correlationId, int commands, ReadOnlySequence<byte> root, long estimate, OperationIdentity operation,
        ForwardedDeadline deadline)
    {
        var inPlace = _charged == 0;
        var input = inPlace ? 0 : _charged - LockBudget.RegistrationBytes;
        var origin = new ForwardedOrigin(_replies, correlationId, root, _writes.Budget, input, estimate, operation, deadline);
        _inputs?.BeforeForwardedRegistration?.Invoke(_reset);
        var accepted = _holdings.TryRegister(origin);
        if (accepted)
        {
            Volatile.Write(ref _charged, 0);
        }

        _inputs?.AfterForwardedRegistration?.Invoke(accepted, _reset);
        if (!accepted)
        {
            return null;
        }

        origin.ReserveReply(commands);
        return origin;
    }

    // The decoded key and the encoded commands live beside the encoded body until the write ends.
    private static long InputBytes(EntityTable table, in EntityKey key, UpdateInput? update)
    {
        var commands = update is null ? 0 : UpdateCommands.Length(table.Layout.Structure, update.Commands);
        return checked(commands + key.CompositeBytes());
    }

    // The array of the decoded commands of an update, which the master holds beside the encoded body; a caller on the
    // master holds its own.
    private static long DecodedBytes(UpdateInput? update) =>
        update is null ? 0 : MemoryBudget.ArrayBytes<UpdateCommand>(update.Commands.Length);

    // The reply of a request the budget of the master cannot hold. That refusal is the lowest condition of
    // the request (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance"), so it is read
    // first and the word after it: a master that is Closed or Faulted answers as its write path would, the
    // barrier of the close or the fault (Writes.ForwardedOrigin.RefusalOf), and the closed charge of the
    // budget never decides the outcome alone. Its reply is uncharged.
    private void Refuse(ulong correlationId, LatticeException memory)
    {
        var state = _writes.Lifecycle.Read();

        _replies.Owe();
        _replies.Refuse(correlationId, charge: 0, state.HasEnded ? ForwardedOrigin.RefusalOf(NotExecutedFailure.OfEnd(state)) : memory, indexId: null);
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
