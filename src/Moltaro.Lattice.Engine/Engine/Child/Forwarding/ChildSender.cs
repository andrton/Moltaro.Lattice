using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// The only writer to the child's socket once it is following. Send the
// newest Applied before each request frame or on its own when idle, and a
// Heartbeat once nothing was sent for the interval the master asked for.
// PendingRequests owns queue order, reply matching and the deadlines, that of each send included.
// Socket storage stays with the connection until both loops have stopped.
internal sealed class ChildSender(MasterLink link, PendingRequests pending, EngineTestInputs? inputs)
{
    // Completed by the next wake; the sender makes it before it looks for work, so that a wake after the
    // look completes the signal it waits on.
    private TaskCompletionSource? _signal;

    // The newest sequence the follower has applied, and whether it has published one; the last one sent.
    private long _applied = -1;

    private long _sentApplied = -1;

    private readonly TimeProvider _time = inputs?.ChildSilenceTime ?? TimeProvider.System;

    // When the last send ended, and whether the timer of the next Heartbeat has run since it was set.
    private long _lastSent;

    private volatile bool _timerRan;

    public bool Ended => pending.Ended;

    internal int QueuedCount => pending.QueuedCount;

    public bool TryQueue(ForwardedCall call, CancellationToken cancellationToken)
    {
        if (!pending.TryQueue(call, cancellationToken))
        {
            return false;
        }

        Wake();
        return true;
    }

    public void Withdraw(ForwardedCall call) => pending.Withdraw(call);

    // For the inspection of the tests (Forwarder.ReportHeld).
    public void ReportHeld(List<HeldArray> held) => pending.ReportHeld(held);

    // For the follower: everything up to the sequence is applied; the sender tells the master.
    public void Acknowledge(ulong applied)
    {
        Volatile.Write(ref _applied, (long)applied);
        Wake();
    }

    // Either loop can end the link. End pending requests before waiting
    // for the other loop, which may be paused for memory or application.
    public async Task RunAsync(CancellationTokenSource ending)
    {
        var token = ending.Token;

        // One timer for the connection, set again only once it has run, so that a send costs a look at the clock. A wait
        // with a timeout instead allocated about 110 bytes more for each forwarded write.
        var interval = TimeSpan.FromMilliseconds(link.Master.HeartbeatIntervalMilliseconds);
        await using var timer = PeerDeadline.CreateTimer(_time, static state => ((ChildSender)state!).OnTimer(), this);
        _lastSent = _time.GetTimestamp();
        timer.Change(interval, Timeout.InfiniteTimeSpan);
        pending.Start(ending);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var signal = Signal();
                if (pending.TakeNext(out var request) is { } call)
                {
                    try
                    {
                        await SendAsync(call, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        pending.FinishSend();
                    }
                }
                else if (request is { } message)
                {
                    AddApplied();
                    LockCodec.AddRequest(link.Connection, message);
                    await FlushAsync(final: false, token).ConfigureAwait(false);
                }
                else if (AddApplied())
                {
                    await FlushAsync(final: false, token).ConfigureAwait(false);
                }
                else if (_timerRan)
                {
                    _timerRan = false;
                    var left = interval - _time.GetElapsedTime(_lastSent);
                    if (left <= TimeSpan.Zero)
                    {
                        link.Connection.Add(FrameKindEnum.Heartbeat, 0, []);
                        await FlushAsync(final: false, token).ConfigureAwait(false);
                        left = interval;
                    }

                    timer.Change(PeerDeadline.TimerDelay(left), Timeout.InfiniteTimeSpan);
                }
                else
                {
                    await signal.Task.WaitAsync(token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception failure)
        {
            pending.RecordLoss(failure);
        }
        finally
        {
            pending.End();
            await ending.CancelAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask SendAsync(ForwardedCall call, CancellationToken cancellationToken)
    {
        var request = call.Request;
        for (var index = 0; index < request.FrameCount; index++)
        {
            var last = index == request.FrameCount - 1;
            AddApplied();
            link.AddRequest(call.CorrelationId, request, index);
            await FlushAsync(last, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask FlushAsync(bool final, CancellationToken cancellationToken)
    {
        var remaining = link.Connection.TakeOutgoing();
        while (!remaining.IsEmpty)
        {
            inputs?.BeforeChildSendAdmission?.Invoke(remaining);
            if (!pending.AdmitSend(final))
            {
                throw new OperationCanceledException("The connection to the master has ended.");
            }

            var sent = await link.Connection.SendPartAsync(remaining, inputs?.ChildSocketSend, cancellationToken).ConfigureAwait(false);
            if (sent == 0)
            {
                throw new IOException("The master stopped receiving frames.");
            }

            remaining = remaining[sent..];
            pending.SentPart(onlyPartOfFinal: final && !remaining.IsEmpty);
        }

        _lastSent = _time.GetTimestamp();
    }

    // Adds an Applied of the newest applied sequence when it was not sent yet; false when there is none to
    // send.
    private bool AddApplied()
    {
        var applied = Volatile.Read(ref _applied);

        if (applied < 0 || applied == _sentApplied)
        {
            return false;
        }

        link.AddApplied((ulong)applied);
        _sentApplied = applied;

        return true;
    }

    private TaskCompletionSource Signal()
    {
        var signal = Volatile.Read(ref _signal);

        if (signal is null)
        {
            var made = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            signal = Interlocked.CompareExchange(ref _signal, made, null) ?? made;
        }

        return signal;
    }

    public void Wake() => Interlocked.Exchange(ref _signal, null)?.TrySetResult();

    private void OnTimer()
    {
        _timerRan = true;
        Wake();
    }
}
