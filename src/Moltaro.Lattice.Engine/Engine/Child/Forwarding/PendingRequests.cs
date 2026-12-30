using System.Net.Sockets;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// The calls of one connection to the master, in one list in the order of admission, from the queue to the
// answer: which is sent next, and how each ends. The lock protects the membership of the list, the decision
// on each outcome, possible delivery, the timers and the end of the link; outcomes are published and the
// link is cancelled outside it. See "A write through a child" in milestone-1-engine-contract.md, with the
// order of the locks.
internal sealed class PendingRequests
{
    private readonly InstanceLifecycle _lifecycle;
    private readonly MemoryBudget _budget;
    private readonly TimeSpan _interval;
    private readonly Lock _lock = new();
    private readonly Dictionary<ulong, ForwardedCall> _unanswered = [];
    private readonly TimeProvider _time;
    private readonly Action<ulong>? _beforeEvidenceDecision;
    private ITimer? _timer;

    // The start of the part of a send in the socket, and the timer of its deadline (ArmSend).
    private long? _partStarted;
    private ITimer? _sendTimer;
    private readonly Action<CancellationToken>? _afterMasterTimeout;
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

    // Completed by the next wake; not under the lock.
    private TaskCompletionSource? _signal;

    // The queue of one connection, with the lock connection whose requests it sends in order with the calls.
    public PendingRequests(LatticeDatabaseOptions options, InstanceLifecycle lifecycle, PositionClock clock, MemoryBudget budget,
        EngineTestInputs? inputs)
    {
        _lifecycle = lifecycle;
        _budget = budget;
        _interval = options.SlowPeerTimeout;
        _time = inputs?.DeliveryTime ?? TimeProvider.System;
        _beforeEvidenceDecision = inputs?.BeforeChildEvidenceDecision;
        _afterMasterTimeout = inputs?.AfterMasterTimeout;
        Locks = new ChildLockConnection(options, clock, inputs?.OperationTime ?? TimeProvider.System, Wake, LoseLocks, budget);
    }

    public ChildLockConnection Locks { get; }

    // Cancelled when this connection ends, for a call that waits before it is queued.
    public CancellationToken Disconnected => Locks.Disconnected;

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

    // For the sender, which takes the signal before it looks for work, so that a wake after the look
    // completes the signal it waits on.
    public TaskCompletionSource Signal()
    {
        var signal = Volatile.Read(ref _signal);

        if (signal is null)
        {
            var made = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            signal = Interlocked.CompareExchange(ref _signal, made, null) ?? made;
        }

        return signal;
    }

    // There may be work for the sender: a call or a lock request in the queue, a newer applied sequence, or a
    // heartbeat that is due (the timer of ChildSender.RunAsync).
    public void Wake() => Interlocked.Exchange(ref _signal, null)?.TrySetResult();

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

    // A loop of the connection failed. From here on the queue admits nothing and the sender takes nothing; End
    // refuses what is still queued.
    public void RecordLoss(Exception failure)
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            failed = StopTaken(failure is IOException or SocketException ? LatticeStatusReasonEnum.ConnectionLost : LatticeStatusReasonEnum.Unknown);
        }

        PublishEnd();
        FailTaken(failed);
    }

    // The first cause is frozen under the request lock. Publish it only
    // after invalidating every grant and closing lock admission outside it.
    private void PublishEnd()
    {
        Locks.End();
        _reported = _endReason;
    }

    // For a ready child whose reader read no byte from its master for PeerSilenceTimeout (Replication.ReadProgress):
    // the link ends with MasterTimeout, unless it has ended already. Under the lock here, because stopping
    // admission and freezing delivery evidence are one decision.
    public void ExpireReceive()
    {
        ForwardedCall? failed;
        lock (_lock)
        {
            if (_ended)
            {
                return;
            }

            failed = StopTaken(LatticeStatusReasonEnum.MasterTimeout);
        }

        StopExpired(failed, receive: true);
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
                var state = _lifecycle.Read();
                if (_ended || state.HasEnded || token.IsCancellationRequested)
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

                call.PrecedingLocks = Locks.Enqueued;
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

            refusal = call.QueueRefusal(_lifecycle, _ended, expired: false);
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
                if (Locks.TryDequeue(out var next, _queued?.PrecedingLocks ?? long.MaxValue))
                {
                    request = next;
                    return null;
                }

                if (_queued is null)
                {
                    return null;
                }

                call = _queued;
                refusal = call.QueueRefusal(_lifecycle, ended: false, Expired(call, now));
                if (refusal is null)
                {
                    // If the table cannot grow, shutdown must still find
                    // this call in the queue and decide it there.
                    var id = _lastId + 1;
                    _unanswered.Add(id, call);
                    _lastId = id;
                    call.CorrelationId = id;
                    ForwardEncoding.WriteTimeLeft(call.Request, _interval - _time.GetElapsedTime(call.QueuedAt, now));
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
            if (_ended || _lifecycle.Read().IsFaulted)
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
                call.ReleaseRequest(_budget);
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

    // For the tests (EngineDatabase.UnderWay).
    public void ReportActivity(EngineActivity activity)
    {
        lock (_lock)
        {
            activity.AddIf(_first is not null || _sending is not null, "a request of the child has not ended");
            activity.AddIf(_partStarted is not null, "a send of the child has not ended");
        }

        activity.AddIf(Locks.HasRequests, "a lock request of the child has no reply");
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
            if (_time.GetElapsedTime(started, now) < _interval)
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
                refusal = call.QueueRefusal(_lifecycle, ended: false, expired: true);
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

        _endReason = reason;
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
                refusal = call.QueueRefusal(_lifecycle, ended: true, expired: false);
                Remove(call);
            }

            call.Fail(refusal!);
        }
    }

    private bool TakenExpired(long now) =>
        (_first != _queued && Expired(_first!, now)) || (_waited is { CorrelationId: not 0 } waited && Expired(waited, now));

    private bool Expired(ForwardedCall call, long now) => _time.GetElapsedTime(call.QueuedAt, now) >= _interval;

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
            due = PeerDeadline.TimerDelay(_interval - _time.GetElapsedTime(start));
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
            due = PeerDeadline.TimerDelay(_interval - _time.GetElapsedTime(started));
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

        // The request being sent is released by the sender alone (FinishSend).
        if (call != _sending)
        {
            call.ReleaseRequest(_budget);
        }
    }
}
