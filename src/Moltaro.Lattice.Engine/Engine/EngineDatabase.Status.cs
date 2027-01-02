namespace Moltaro.Lattice.Engine;

internal sealed partial class EngineDatabase
{
    // Sampling uses only managed scalars. An observation can race disposal of
    // the native arena. Repeat only across a lifecycle transition, each of which
    // is work of far longer than a look. Counters do not have to stand still.
    public LatticeDatabaseStatus GetLocalStatus()
    {
        var child = _options.Role == LatticeRoleEnum.Child;
        while (true)
        {
            var state = _lifecycle.Read().State;
            var ready = state == LatticeDatabaseStateEnum.Ready;
            var hasBudget = state is not (LatticeDatabaseStateEnum.Created or LatticeDatabaseStateEnum.Closed);
            var load = Volatile.Read(ref _instance)?.Parts;
            var parts = ready ? load : null;
            var following = child ? _followingLoop : null;
            var follower = ready ? following?.Current : null;
            var position = parts?.Clock.Position;
            var pending = child ? null : parts?.Delivery.PendingBytes;
            var queued = child ? follower?.QueuedWrites : parts?.Coordinator.QueuedWrites;
            var durable = ready ? Volatile.Read(ref _durable) : null;
            var checkpointFailures = durable?.Checkpoint.Failures;
            long? limit = hasBudget ? _budget.Limit : null;
            long? used = hasBudget ? _budget.Charged : null;
            // On disconnect the follower records loss before clearing a pause.
            // Read the pause first so its removal cannot hide the loss.
            var reason = follower?.Pause ?? LatticeStatusReasonEnum.None;
            if (durable is { Store.IsNotConfirming: true })
            {
                reason = LatticeStatusReasonEnum.StoreNotConfirming;
            }

            // None at the first open, which ends when it fails.
            var loss = following?.Loss ?? LatticeStatusReasonEnum.None;
            var connection = LatticeConnectionStateEnum.NotApplicable;

            if (child)
            {
                connection = state switch
                {
                    LatticeDatabaseStateEnum.Created or LatticeDatabaseStateEnum.Closed => LatticeConnectionStateEnum.Inactive,
                    LatticeDatabaseStateEnum.Connecting => LatticeConnectionStateEnum.Connecting,
                    LatticeDatabaseStateEnum.Faulted => LatticeConnectionStateEnum.Disconnected,
                    LatticeDatabaseStateEnum.Ready when loss != LatticeStatusReasonEnum.None => LatticeConnectionStateEnum.Disconnected,
                    _ => LatticeConnectionStateEnum.Connected,
                };

                // While the child loads, the only reason left of the time before is that its last load failed.
                var isAway = state is LatticeDatabaseStateEnum.Ready or LatticeDatabaseStateEnum.Connecting;
                var isLoading = state is LatticeDatabaseStateEnum.Loading or LatticeDatabaseStateEnum.CatchingUp;
                if ((isAway && loss != LatticeStatusReasonEnum.None) || (isLoading && loss == LatticeStatusReasonEnum.ReloadFailed))
                {
                    reason = loss;
                }

                // A view can be inside only in the old load of a child that loads again, which waits for it to leave.
                if (state == LatticeDatabaseStateEnum.Loading && load is { Epochs.HoldsView: true })
                {
                    reason = LatticeStatusReasonEnum.ViewCallback;
                }
            }

            if (state == LatticeDatabaseStateEnum.Faulted)
            {
                // A child that did not get the memory for its database can be helped by more of it.
                reason = loss == LatticeStatusReasonEnum.Memory ? loss : LatticeStatusReasonEnum.Faulted;
            }

            // A Ready instance has parts, unless a child began to load again since the first look.
            var end = _lifecycle.Read();
            if (state == end.State && (parts is not null || !ready))
            {
                return new LatticeDatabaseStatus(_options.Role, state, DateTimeOffset.UtcNow, position, connection,
                    reason, end.MaintenanceFailure, limit, used, pending, queued, checkpointFailures);
            }
        }
    }
}
