namespace Moltaro.Lattice.Engine;

internal sealed partial class EngineDatabase
{
    // Sampling uses only managed scalars. An observation can race disposal of
    // the native arena. Repeat only across a lifecycle transition, of which
    // an instance has a fixed number. Counters do not have to stand still.
    public LatticeDatabaseStatus GetLocalStatus()
    {
        var child = _options.Role == LatticeRoleEnum.Child;
        while (true)
        {
            var state = _lifecycle.Read().State;
            var ready = state == LatticeDatabaseStateEnum.Ready;
            var hasBudget = state is not (LatticeDatabaseStateEnum.Created or LatticeDatabaseStateEnum.Closed);
            var parts = ready ? Volatile.Read(ref _instance)?.Parts : null;
            var follower = ready && child ? Volatile.Read(ref _follower) : null;
            var position = parts?.Clock.Position;
            var pending = child ? null : parts?.Delivery.PendingBytes;
            var queued = child ? follower?.QueuedWrites : parts?.Coordinator.QueuedWrites;
            var checkpointFailures = ready ? Volatile.Read(ref _checkpoint)?.Failures : null;
            long? limit = hasBudget ? _budget.Limit : null;
            long? used = hasBudget ? _budget.Charged : null;
            // On disconnect the follower records loss before clearing a pause.
            // Read the pause first so its removal cannot hide the loss.
            var reason = follower?.Pause ?? LatticeStatusReasonEnum.None;
            var loss = follower?.Loss ?? LatticeStatusReasonEnum.None;
            var connection = LatticeConnectionStateEnum.NotApplicable;

            if (child)
            {
                connection = state switch
                {
                    LatticeDatabaseStateEnum.Created or LatticeDatabaseStateEnum.Closed => LatticeConnectionStateEnum.Inactive,
                    LatticeDatabaseStateEnum.Connecting => LatticeConnectionStateEnum.Connecting,
                    LatticeDatabaseStateEnum.Faulted => LatticeConnectionStateEnum.Disconnected,
                    _ => LatticeConnectionStateEnum.Connected,
                };
                if (loss != LatticeStatusReasonEnum.None)
                {
                    connection = LatticeConnectionStateEnum.Disconnected;
                    reason = loss;
                }
            }

            if (state == LatticeDatabaseStateEnum.Faulted)
            {
                reason = LatticeStatusReasonEnum.Faulted;
            }

            var end = _lifecycle.Read();
            if (state == end.State)
            {
                return new LatticeDatabaseStatus(_options.Role, state, DateTimeOffset.UtcNow, position, connection,
                    reason, end.MaintenanceFailure, limit, used, pending, queued, checkpointFailures);
            }
        }
    }
}
