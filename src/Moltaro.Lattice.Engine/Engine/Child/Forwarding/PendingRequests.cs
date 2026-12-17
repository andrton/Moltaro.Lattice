using System.Net.Sockets;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// One ordered list for a connection. All calls get the same interval on
// admission, so the oldest outstanding call has the earliest deadline, but for
// a delete that waited for the reserve of its child, whose interval runs from
// its call (_waited). Taken requests precede the queue. Their correlations can be answered in
// any order. An early answer leaves the current send in the list until it
// finishes. See "A write through a child" in milestone-1-engine-contract.md.
//
// The lock protects membership, the decision on each outcome, possible
// delivery, timer changes and shutdown. It can take the budget's notification
// lock when returning a body. The budget never calls back under that lock.
// Publish outcomes and cancel the link outside the lock. Only the sender
// releases its current request, even if a deadline ends the caller first.
// The receive clock is independent. It shares this lock so that observing
// expiry, stopping admission and freezing delivery evidence are one decision.
internal sealed class PendingRequests(InstanceLifecycle lifecycle, MemoryBudget budget, TimeSpan interval, EngineTestInputs? inputs)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ulong, ForwardedCall> _unanswered = [];
    private readonly TimeProvider _time = inputs?.DeliveryTime ?? TimeProvider.System;
    private readonly Action<ulong>? _beforeEvidenceDecision = inputs?.BeforeChildEvidenceDecision;
    private ITimer? _timer;

    // The start of the part of a send in the socket, and the timer of its deadline (ArmSend).
    private long? _partStarted;
    private ITimer? _sendTimer;
    private readonly TimeProvider _silenceTime = inputs?.SilenceTime ?? TimeProvider.System;
    private readonly Action<CancellationToken>? _afterMasterTimeout = inputs?.AfterMasterTimeout;
    private ITimer? _receiveTimer;
    private TimeSpan _receiveTimeout;
    private long? _receiveStarted;
    private ForwardedCall? _first;
    private ForwardedCall? _last;
    private ForwardedCall? _queued;
    private ForwardedCall? _sending;

    // The delete that waited for the reserve of its child, from its admission until it leaves the list: at most
    // one, since one delete holds the reserve at a time. Its deadline may come before that of the oldest call.
    private ForwardedCall? _waited;
    private ulong _lastId;
    private volatile bool _ended;

    public bool Ended => _ended;

    // Set before the sender takes its first call. Before the loops start
    // only queued calls can expire, and they never cancel the connection.
    private CancellationTokenSource? _ending;

    public ChildLockConnection? Locks { get; set; }

    public void Start(CancellationTokenSource ending)
    {
        lock (_lock)
        {
            _ending = ending;
        }

        if (_ended)
        {
            ending.Cancel();
        }
    }

    public void LoseLocks()
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            if (_ended)
            {
                return;
            }

            failed = StopTaken(TakenExpired(_time.GetTimestamp())
                ? LatticeStatusReasonEnum.WriteTimeout
                : LatticeStatusReasonEnum.ConnectionLost);
        }

        StopExpired(failed);
    }

    // Membership changes under the lock. Inspection sees only the count.
    private int _queuedCount;

    internal int QueuedCount => Volatile.Read(ref _queuedCount);

    // Either loop can end the link. A later cancellation or socket error during
    // teardown cannot replace the decision that caused it.
    private LatticeStatusReasonEnum _endReason;
    private volatile LatticeStatusReasonEnum _reported;

    public LatticeStatusReasonEnum EndReason => _reported;

    public void RecordLoss(Exception failure)
    {
        lock (_lock)
        {
            RecordEnd(failure is IOException or SocketException ? LatticeStatusReasonEnum.ConnectionLost : LatticeStatusReasonEnum.Unknown);
        }

        PublishEnd();
    }

    private void RecordEnd(LatticeStatusReasonEnum reason)
    {
        if (_endReason == LatticeStatusReasonEnum.None)
        {
            _endReason = reason;
        }
    }

    // The first cause is frozen under the request lock. Publish it only
    // after invalidating every grant and closing lock admission outside it.
    private void PublishEnd()
    {
        Locks?.End();
        _reported = _endReason;
    }

    // Called only for an unbuffered frame after the child becomes ready.
    // The timer is reused and does not run during local application.
    public void BeginReceive(TimeSpan timeout)
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            if (_ended)
            {
                throw new OperationCanceledException("The connection to the master has ended.");
            }

            var start = _silenceTime.GetTimestamp();
            _receiveTimer ??= PeerDeadline.CreateTimer(_silenceTime,
                static state => ((PendingRequests)state!).CheckReceive(complete: false, timer: true), this);
            _receiveTimeout = timeout;
            _receiveStarted = start;
            var remaining = timeout - _silenceTime.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero)
            {
                ArmReceive(remaining);
                return;
            }

            failed = StopTaken(LatticeStatusReasonEnum.MasterTimeout);
        }

        StopExpired(failed, receive: true);
        throw new OperationCanceledException("The connection to the master has ended.");
    }

    public void Received(bool complete)
    {
        if (!CheckReceive(complete, timer: false))
        {
            throw new OperationCanceledException("The connection to the master has ended.");
        }
    }

    // A queued notification from an earlier wait can arrive during this
    // one. Check the current start, even when dispatch was delayed. A short
    // socket read never changes the start or retires the timer.
    private bool CheckReceive(bool complete, bool timer)
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            if (_ended || _receiveStarted is not { } start)
            {
                return false;
            }

            var remaining = _receiveTimeout - _silenceTime.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero)
            {
                if (complete)
                {
                    _receiveStarted = null;
                    _receiveTimer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                else if (timer)
                {
                    ArmReceive(remaining);
                }

                return true;
            }

            failed = StopTaken(LatticeStatusReasonEnum.MasterTimeout);
        }

        StopExpired(failed, receive: true);
        return false;
    }

    // System timers truncate sub-millisecond delays to zero. An early
    // callback must not requeue itself immediately until time catches up.
    // Only the notification is rounded, never the deadline.
    private void ArmReceive(TimeSpan remaining)
    {
        var delay = remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining;
        _receiveTimer!.Change(delay, Timeout.InfiniteTimeSpan);
    }

    public bool TryQueue(ForwardedCall call, CancellationToken token)
    {
        // An inline callback before admission finds no link. Read the token
        // itself again under the lock before admitting the call.
        var admitted = false;
        try
        {
            call.WithdrawOn(token);
            lock (_lock)
            {
                var state = lifecycle.Read();
                if (_ended || state.IsLost || state.RefusesReads || token.IsCancellationRequested)
                {
                    return false;
                }

                // Timer setup counts against the interval. Until it succeeds
                // the caller still owns the body, so publish no link to it.
                call.QueuedAt = call.WaitedFrom ?? _time.GetTimestamp();
                if (_last is null)
                {
                    _timer ??= PeerDeadline.CreateTimer(_time, static state => ((PendingRequests)state!).Expire(), this);
                    Arm(call);
                    _first = call;
                }
                else
                {
                    call.Previous = _last;
                    _last.Next = call;
                }

                call.PrecedingLocks = Locks?.Enqueued ?? 0;
                _last = call;
                _queued ??= call;
                _queuedCount++;
                if (call.WaitedFrom is not null)
                {
                    _waited = call;
                    Arm(_first);
                }

                admitted = true;
                return true;
            }
        }
        finally
        {
            if (!admitted)
            {
                call.Unregister();
            }
        }
    }

    public void Withdraw(ForwardedCall call)
    {
        Exception? refusal;
        lock (_lock)
        {
            // A delayed callback can still find the call linked after take.
            if (call.CorrelationId != 0 || (call.Previous is null && _first != call))
            {
                return;
            }

            refusal = call.QueueRefusal(lifecycle, _ended, expired: false);
            Remove(call);
        }

        call.Fail(refusal!);
    }

    public ForwardedCall? TakeNext() => TakeNext(out _);

    public ForwardedCall? TakeNext(out LockRequest? request)
    {
        request = null;
        ForwardedCall? failed;
        while (true)
        {
            ForwardedCall call;
            Exception? refusal;
            lock (_lock)
            {
                if (_ended)
                {
                    return null;
                }

                var now = _time.GetTimestamp();
                if (TakenExpired(now))
                {
                    failed = StopTaken(LatticeStatusReasonEnum.WriteTimeout);
                    break;
                }

                // This gate may enter the lock outbox. The outbox only notifies
                // the sender or tears down the link after dropping its own gate.
                if (Locks is { } locks && locks.TryDequeue(out var next, _queued?.PrecedingLocks ?? long.MaxValue))
                {
                    request = next;
                    return null;
                }

                if (_queued is null)
                {
                    return null;
                }

                call = _queued;
                refusal = call.QueueRefusal(lifecycle, ended: false, Expired(call, now));
                if (refusal is null)
                {
                    // If the table cannot grow, shutdown must still find
                    // this call in the queue and decide it there.
                    var id = _lastId + 1;
                    _unanswered.Add(id, call);
                    _lastId = id;
                    call.CorrelationId = id;
                    ForwardEncoding.WriteTimeLeft(call.Request, interval - _time.GetElapsedTime(call.QueuedAt, now));
                    call.Unregister();
                    _queued = call.Next;
                    _queuedCount--;
                    _sending = call;
                    return call;
                }

                Remove(call);
            }

            call.Fail(refusal);
        }

        StopExpired(failed);
        return null;
    }

    // Before every socket attempt, even a retry of the final byte. A lost
    // completion or an exception after admission cannot disprove delivery.
    public bool AdmitSend(bool final)
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            if (_ended || lifecycle.Read().IsFaulted)
            {
                return false;
            }

            var now = _time.GetTimestamp();
            if (!TakenExpired(now))
            {
                _partStarted = now;
                ArmSend();

                if (final)
                {
                    _sending!.MayHaveArrived = true;
                }

                return true;
            }

            failed = StopTaken(LatticeStatusReasonEnum.WriteTimeout);
        }

        StopExpired(failed);
        return false;
    }

    // After the socket took a part of a send: the next part starts the interval of the send again. A final
    // frame the socket took only in part has not arrived.
    public void SentPart(bool onlyPartOfFinal)
    {
        lock (_lock)
        {
            if (_ended)
            {
                return;
            }

            _partStarted = null;
            ArmSend();

            if (onlyPartOfFinal)
            {
                _sending!.MayHaveArrived = false;
            }
        }
    }

    public void FinishSend()
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            var call = _sending!;
            _sending = null;
            if (_ended)
            {
                call.ReleaseRequest(budget);
                return;
            }

            // In particular, an early refusal cannot make a late final
            // completion retire a deadline and let another write through.
            if (!TakenExpired(_time.GetTimestamp()))
            {
                if (!_unanswered.ContainsKey(call.CorrelationId))
                {
                    Remove(call);
                }

                return;
            }

            failed = StopTaken(LatticeStatusReasonEnum.WriteTimeout);
        }

        StopExpired(failed);
    }

    // For the inspection of the tests: the arrays of every call in the list, sent or answered, whose request is held.
    public void ReportHeld(List<HeldArray> held)
    {
        lock (_lock)
        {
            for (var call = _first; call is not null; call = call.Next)
            {
                call.ReportHeld(held);
            }
        }
    }

    public ForwardedCall? Find(ulong id)
    {
        lock (_lock)
        {
            return _unanswered.GetValueOrDefault(id);
        }
    }

    // Validate outside the lock. A later write can still have a timely reply
    // at the instant we discover that the oldest write has expired.
    public void Answer(ForwardedCall call, in ForwardedReply reply, string? indexName)
    {
        _beforeEvidenceDecision?.Invoke(call.CorrelationId);
        bool accept;
        bool stop;
        ForwardedCall? failed;
        lock (_lock)
        {
            if (_ended)
            {
                throw new OperationCanceledException("The connection to the master has ended.");
            }

            var now = _time.GetTimestamp();
            stop = TakenExpired(now);
            accept = !Expired(call, now);
            if (accept)
            {
                _unanswered.Remove(call.CorrelationId);
                if (call != _sending)
                {
                    Remove(call);
                }
            }

            failed = stop ? StopTaken(LatticeStatusReasonEnum.WriteTimeout) : null;
        }

        if (accept)
        {
            call.Answer(reply, indexName);
        }

        if (stop)
        {
            StopExpired(failed);
        }
    }

    // One instant decides all the evidence in a valid Closed. Either loop
    // can then drain the queue, checking cancellation at each removal.
    public void Closed()
    {
        _beforeEvidenceDecision?.Invoke(0);
        ForwardedCall? failed;
        lock (_lock)
        {
            failed = StopTaken(LatticeStatusReasonEnum.MasterClosed, _time.GetTimestamp());
        }

        PublishEnd();
        FailTaken(failed);
    }

    public void End()
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            failed = StopTaken(LatticeStatusReasonEnum.Unknown);
        }

        PublishEnd();
        FailTaken(failed);
        DrainQueue();
    }

    // After both loops, before disposing their shared cancellation source.
    public async ValueTask DisposeTimerAsync()
    {
        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
        }

        if (_receiveTimer is not null)
        {
            await _receiveTimer.DisposeAsync().ConfigureAwait(false);
        }

        if (_sendTimer is not null)
        {
            await _sendTimer.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The deadline of a send passed: the link ends as an expired taken call ends it, or with ConnectionLost.
    private void ExpireSend()
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            if (_ended || _partStarted is not { } started)
            {
                return;
            }

            var now = _time.GetTimestamp();
            if (_time.GetElapsedTime(started, now) < interval)
            {
                ArmSend();
                return;
            }

            failed = StopTaken(TakenExpired(now) ? LatticeStatusReasonEnum.WriteTimeout : LatticeStatusReasonEnum.ConnectionLost);
        }

        StopExpired(failed);
    }

    private void Expire()
    {
        ForwardedCall? failed;
        while (true)
        {
            ForwardedCall call;
            Exception? refusal;
            lock (_lock)
            {
                if (_ended || _first is null)
                {
                    return;
                }

                var now = _time.GetTimestamp();
                var earliest = Earliest();
                if (!Expired(earliest, now))
                {
                    Arm(_first);
                    return;
                }

                // A taken call ends the link at its deadline; a queued one is refused.
                if (earliest.CorrelationId != 0)
                {
                    failed = StopTaken(LatticeStatusReasonEnum.WriteTimeout);
                    break;
                }

                call = earliest;
                refusal = call.QueueRefusal(lifecycle, ended: false, expired: true);
                Remove(call);
            }

            call.Fail(refusal!);
        }

        StopExpired(failed);
    }

    private void StopExpired(ForwardedCall? failed, bool receive = false)
    {
        PublishEnd();
        if (receive)
        {
            _afterMasterTimeout?.Invoke(_ending!.Token);
        }

        FailTaken(failed);
        DrainQueue();
        _ending?.Cancel();
    }

    // Under the lock, freeze delivery evidence before any late send result.
    // Reuse the links of unanswered calls for publication outside the lock.
    private ForwardedCall? StopTaken(LatticeStatusReasonEnum reason, long? closedAt = null)
    {
        if (_ended)
        {
            return null;
        }

        _ended = true;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _receiveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _sendTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ForwardedCall? failed = null;
        while (_first is { } call && call != _queued)
        {
            Remove(call);
            if (_unanswered.Remove(call.CorrelationId))
            {
                if (closedAt is { } now && !Expired(call, now))
                {
                    call.MayHaveArrived = false;
                }

                call.Next = failed;
                failed = call;
            }
        }

        RecordEnd(reason);
        return failed;
    }

    private static void FailTaken(ForwardedCall? failed)
    {
        while (failed is { } call)
        {
            failed = call.Next;
            call.Next = null;
            call.Fail(call.MayHaveArrived ? ForwardedCall.Unknown() : ForwardedCall.NotExecuted());
        }
    }

    private void DrainQueue()
    {
        while (true)
        {
            ForwardedCall call;
            Exception? refusal;
            lock (_lock)
            {
                if (_queued is null)
                {
                    return;
                }

                call = _queued;
                refusal = call.QueueRefusal(lifecycle, ended: true, expired: false);
                Remove(call);
            }

            call.Fail(refusal!);
        }
    }

    private bool TakenExpired(long now) =>
        (_first != _queued && Expired(_first!, now)) || (_waited is { CorrelationId: not 0 } waited && Expired(waited, now));

    private bool Expired(ForwardedCall call, long now) => _time.GetElapsedTime(call.QueuedAt, now) >= interval;

    // Under the lock: the call whose deadline comes first, the head or the delete that waited for the reserve.
    private ForwardedCall Earliest() => _waited is { } waited && waited.QueuedAt < _first!.QueuedAt ? waited : _first!;

    // Under the lock. The timer can wake late or deliver a stale notification.
    // The timestamp of the current head, or of a delete that waited before it, remains authoritative.
    private void Arm(ForwardedCall? head)
    {
        var due = Timeout.InfiniteTimeSpan;
        if (head is not null)
        {
            var start = _waited is { } waited && waited.QueuedAt < head.QueuedAt ? waited.QueuedAt : head.QueuedAt;
            var remaining = interval - _time.GetElapsedTime(start);
            due = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        _timer!.Change(due, Timeout.InfiniteTimeSpan);
        ArmSend();
    }

    // Under the lock. Every send has the interval from the start of each part the socket is given (exception
    // X6). A call admitted before the part began expires no later, so the timer of the part runs only while
    // no such call heads the list; a new head is checked here again (Arm).
    private void ArmSend()
    {
        var due = Timeout.InfiniteTimeSpan;
        if (_partStarted is { } started && (_first is null || _first.QueuedAt > started))
        {
            var remaining = interval - _time.GetElapsedTime(started);
            due = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            _sendTimer ??= PeerDeadline.CreateTimer(_time, static state => ((PendingRequests)state!).ExpireSend(), this);
        }

        _sendTimer?.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Remove(ForwardedCall call)
    {
        if (call.CorrelationId == 0)
        {
            _queuedCount--;
            call.Unregister();
        }

        // Before the head is armed again below.
        if (_waited == call)
        {
            _waited = null;
        }

        if (_queued == call)
        {
            _queued = call.Next;
        }

        if (call.Previous is { } previous)
        {
            previous.Next = call.Next;
        }
        else
        {
            _first = call.Next;
            if (!_ended)
            {
                Arm(_first);
            }
        }

        if (call.Next is { } next)
        {
            next.Previous = call.Previous;
        }
        else
        {
            _last = call.Previous;
        }

        call.Previous = null;
        call.Next = null;
        if (call != _sending)
        {
            call.ReleaseRequest(budget);
        }
    }
}
