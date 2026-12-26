using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// The turns of a master's children to load (LatticeDatabaseOptions.ConcurrentChildLoadLimit): the
// first-come line of the connections that wait for a turn, the count of turns held, at most the limit, and
// the line of memory, where loads wait for their memory and the connections of Ready children for a piece of a
// request, by rank (MemoryRankEnum). A wait for a turn or for the memory of a load ends at the master's
// OpenTimeout on the clock of delivery (docs/design/milestone-1-engine-contract.md, "Replication transport
// and initial loading"). The lock protects both lines, the count and every turn.
internal sealed class LoadTurns(int limit, TimeSpan openTimeout, TimeProvider time, MemoryBudget budget,
    Action<long>? beforeReservation = null, Action<long>? beforePieceReservation = null)
{
    // The lock of the budget is taken only inside this one, never the other way (LoadTurn.TryReserveInLine).
    private readonly Lock _lock = new();

    private readonly LinkedList<LoadTurn> _line = [];

    private readonly LinkedList<LoadTurn> _memoryLine = [];

    private int _held;

    public int Limit { get; } = limit;

    public TimeSpan OpenTimeout { get; } = openTimeout;

    public TimeProvider Time { get; } = time;

    public MemoryBudget Budget { get; } = budget;

    // The hook of the tests of the engine (EngineTestInputs.BeforeChildLoadReservation); null otherwise.
    public Action<long>? BeforeReservation { get; } = beforeReservation;

    // The hook of the tests of the engine (EngineTestInputs.BeforeForwardedPieceReservation); null otherwise.
    public Action<long>? BeforePieceReservation { get; } = beforePieceReservation;

    // The connections that wait for a turn.
    public int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _line.Count;
            }
        }
    }

    // The turns held, from the grant to the end of the capture or of the connection.
    public int Held
    {
        get
        {
            lock (_lock)
            {
                return _held;
            }
        }
    }

    // A place in the line, granted at once when a turn is free and nobody waits. Only a connection that
    // waits reads the clock here.
    public LoadTurn Join()
    {
        lock (_lock)
        {
            if (_held < Limit && _line.Count == 0)
            {
                var granted = new LoadTurn(this, since: null);

                Grant(granted, now: null);
                return granted;
            }

            var waiter = new LoadTurn(this, Time.GetTimestamp());

            waiter.Place = _line.AddLast(waiter);
            return waiter;
        }
    }

    // For a child that comes back, which loads nothing: it takes no turn and has a place in the line of memory only.
    public LoadTurn WithoutTurn() => new(this);

    // The protection of the state of the turns (see the class).
    internal Lock Gate => _lock;

    // Under the lock: the waiter leaves the line without a turn.
    internal void Leave(LoadTurn turn)
    {
        _line.Remove(turn.Place!);
        turn.Place = null;
    }

    // Under the lock: a turn frees. The waiters whose OpenTimeout has passed leave the line expired, the oldest
    // other one is granted the turn, and every connection still waiting is told and waits a whole OpenTimeout
    // again.
    internal void Free()
    {
        _held--;

        if (_line.Count == 0)
        {
            return;
        }

        var now = Time.GetTimestamp();

        while (_held < Limit && _line.First is { } head)
        {
            var waiter = head.Value;

            Leave(waiter);

            if (waiter.ExpiredAt(now))
            {
                waiter.Expire();
            }
            else
            {
                Grant(waiter, now);
            }
        }

        for (var place = _line.First; place is not null;)
        {
            var waiter = place.Value;
            place = place.Next;

            if (waiter.ExpiredAt(now))
            {
                Leave(waiter);
                waiter.Expire();
            }
            else
            {
                waiter.Wake(now);
            }
        }
    }

    // Under the lock: the turn joins the line of memory with the rank given, behind every waiter of that rank or a
    // lower one, so that the loads already running go on first and a piece goes ahead of the loads that wait for
    // their first reservation; a leader it passes is told that it no longer leads.
    internal void JoinMemoryLine(LoadTurn turn, MemoryRankEnum rank)
    {
        var leader = _memoryLine.First;
        var place = leader;

        while (place is not null && place.Value.MemoryRank <= rank)
        {
            place = place.Next;
        }

        turn.MemoryRank = rank;
        turn.MemoryPlace = place is not null ? _memoryLine.AddBefore(place, turn) : _memoryLine.AddLast(turn);

        if (leader is not null && _memoryLine.First != leader)
        {
            leader.Value.Signal();
        }
    }

    // Under the lock: whether the turn leads the line of memory, the one that tries.
    internal bool LeadsMemoryLine(LoadTurn turn) => _memoryLine.First == turn.MemoryPlace;

    // Under the lock: the turn leaves the line of memory, and the next one, if any, tries in its place.
    internal void LeaveMemoryLine(LoadTurn turn)
    {
        var led = LeadsMemoryLine(turn);

        _memoryLine.Remove(turn.MemoryPlace!);
        turn.MemoryPlace = null;

        if (led)
        {
            Budget.EndWait();
            _memoryLine.First?.Value.Signal();
        }
    }

    private void Grant(LoadTurn turn, long? now)
    {
        _held++;
        turn.Grant(now);
    }
}
