using Counters = (ulong Sequence, long LastRootId, long Commits);

namespace Moltaro.Lattice.PostgreSql;

// How a call begins and how it ends. A call that was given up can still be out while the next ones run, so what a call
// changes of the session it changes under _gate, in one step with a look at its token. Once that has fired, the next call may
// have begun: the call changes nothing any more but a note of its own that it takes back, and its connection goes with it.
internal sealed partial class PostgreSqlSession
{
    // Protects the connection, the processes, and of the control row what was confirmed and what is in doubt
    // (PostgreSqlSession.Confirmed.cs). Never held across an await. The lock of the partitions is taken inside it.
    private readonly Lock _gate = new();

    // What the session leads with. A call takes it and gives it back at its end, so there is none while a call uses it, also
    // one that was given up, and none once it is lost.
    private StoreConnection? _connection = connection;

    // The server processes of this session that may hold its lock: that of the connection it leads with, and those of later
    // ones that were given the lock, or did not hear the answer, and were not gone on with. A server that does not know one of
    // them says nothing about it, since another server can be asked in between, as an old primary beside the promoted standby.
    // No limit: until the store confirms again each attempt adds one entry of 24 bytes at most, which with the default
    // timeouts and a standby that stays away is one about every 6 seconds, 14,400 or 350 KB a day.
    private readonly List<(int Id, DateTime? Started)> _processes = [connection.Process];

    // Set by the first commit, with which the engine ends its open; read by a read of the journal (ReadJournalAsync).
    private volatile bool _committedOnce;

    // Completes once every connection that a call of this session let go, since the session last took its store, has ended: until
    // then the server may hold the lock of the store for one of them. For the close.
    private Task _ending = Task.CompletedTask;

    // The connection for a call that begins, null when the session has lost it. A call that begins after it was given up finds
    // its token fired and leaves the session as it is.
    private StoreConnection? Take(CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var taken = _connection;
            _connection = null;
            if (taken is { IsOpen: false })
            {
                LetGo(taken);
                return null;
            }

            return taken;
        }
    }

    // The end of the call that took it.
    private void GiveBack(StoreConnection taken, CancellationToken token)
    {
        lock (_gate)
        {
            if (taken.IsOpen && !token.IsCancellationRequested)
            {
                _connection = taken;
            }
            else
            {
                LetGo(taken);
            }
        }
    }

    // Under _gate: the connection ends behind its call, once the driver is done with it.
    private void LetGo(StoreConnection gone) => _ending = Ending(_ending, gone);

    private static Task Ending(Task before, StoreConnection gone)
    {
        var end = gone.DisposeAsync().AsTask();
        return before.IsCompleted ? end : Task.WhenAll(before, end);
    }

    // The last step before a commit is sent, which notes it: from here on the store may hold it, whatever its call says.
    // Stored is what the session saw confirmed, which the commit goes on from.
    private (StoreConnection Taken, Counters Stored, Counters Sent) TakeForCommit(ulong sequence, long lastRootId, CancellationToken token)
    {
        lock (_gate)
        {
            var taken = Take(token) ?? throw LeadershipLost();
            var sent = (sequence, lastRootId, _stored.Commits + 1);
            _sent = (sent, taken);
            return (taken, _stored, sent);
        }
    }

    // The store confirmed the commit. One that was given up meanwhile stays in doubt until the next confirmation of the
    // leadership reads what the store holds.
    private void Committed(StoreConnection taken, Counters sent, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            Confirmed(sent);
            _committedOnce = true;
            AfterCommit(sent.Sequence);
            GiveBack(taken, token);
        }
    }

    // PostgreSQL rolled the commit back, which is in doubt no more, also when it was given up. The note can be that of a later
    // commit by then, over another connection: the same group sent again has the same counters.
    private void RolledBack(StoreConnection taken, CancellationToken token)
    {
        lock (_gate)
        {
            if (_sent?.Over == taken)
            {
                _sent = null;
            }

            GiveBack(taken, token);
        }
    }

    // The session goes on over a new connection, which has the lock and confirmed a commit, if the store holds what the
    // session committed.
    private bool GoOnOver(StoreConnection fresh, (long Number, Counters Counters, bool Base) held, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!Holds(held))
            {
                return false;
            }

            Confirmed(held.Counters);
            _processes.Clear();
            _processes.Add(fresh.Process);
            _ending = Task.CompletedTask;
            _connection = fresh;
            return true;
        }
    }

    // For the reads of the open, which come one at a time before its first commit.
    private StoreConnection LeadingAtOpen() => _connection ?? throw LeadershipLost();
}
