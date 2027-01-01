using Npgsql;
using Counters = (ulong Sequence, long LastRootId, long Commits);

namespace Moltaro.Lattice.PostgreSql;

// What this session saw the store confirm, and the checks that the store still holds it. A store that does not, as after a
// failover to a standby that was behind, keeps the leadership number, and the session can never lead it again.
internal sealed partial class PostgreSqlSession
{
    // The engine's use of the session writes the counters of its commits, and the turn of the maintenance connection, which runs
    // beside it, the count of its transactions of the base. While the leadership number stands, nothing else advances them. So each
    // requires its own to be equal, or more only by a transaction whose reply it lost, and the other's to be at least what was
    // confirmed, since the other goes on meanwhile. It reads the other's before its statement is sent: what is confirmed after
    // the store answered would otherwise look lost. A save reads it once it has its rows, whose commits were confirmed before.

    // Of the control row. Every commit advances the number of commits, also one that changes only the admission state.
    private Counters _stored = (head.Sequence, head.LastRootId, commits);

    // What the control row holds if the commit that is out, or whose outcome is unknown, committed, and the connection it went
    // over, by which a commit that was given up knows its own note; null when there is none.
    private (Counters Counters, StoreConnection Over)? _sent;

    // The transactions of the base, as the generation in the row of the position counts them (Count).
    private long _confirmedBase = baseTransactions;

    // Under _gate: the control row holds these counters, as a commit or a read of the row confirmed. A save reads the count
    // of the commits beside the lock.
    private void Confirmed(Counters counters)
    {
        (_stored.Sequence, _stored.LastRootId) = (counters.Sequence, counters.LastRootId);
        Volatile.Write(ref _stored.Commits, counters.Commits);
        _sent = null;
    }

    // Under _gate: whether the store is the one the session committed to. It may hold the commit whose outcome is unknown,
    // which the engine then settles by its operation ID. The number of commits finds a lost commit that changed neither the
    // sequence nor the last root ID, such as one of refusals or of the admission state alone.
    private bool Holds((long Number, Counters Counters, bool Base) held) =>
        held.Number == leadershipNumber && held.Base && (held.Counters == _stored || held.Counters == _sent?.Counters);

    // After the check of the control row failed, which checks the leadership number as well: true when the number is still the
    // session's own and the store holds what this session last committed, so that the check refused the request itself.
    // Numbers only grow, so a read after the failure tells. One that fails ends the connection, and one on a connection that
    // has ended tells nothing: the leadership is lost then.
    private async ValueTask<bool> StillLeadsAsync(StoreConnection taken, Counters stored, CancellationToken token)
    {
        try
        {
            var held = await ReadHeldAsync(taken, token).ConfigureAwait(false);
            return held.Number == leadershipNumber && held.Counters == stored;
        }
        catch (Exception)
        {
            taken.LetGo();
            return false;
        }
    }

    // The leadership number, the counters of the control row, and whether the store holds every transaction of the base. A
    // missing row reads as the number 0, which no session holds: such a store is not the one the session led.
    private async ValueTask<(long Number, Counters Counters, bool Base)> ReadHeldAsync(StoreConnection target, CancellationToken token)
    {
        var read = new NpgsqlCommand($"""
            SELECT (SELECT number FROM ONLY {schema}.leadership), (SELECT sequence FROM ONLY {schema}.control),
                (SELECT last_root_id FROM ONLY {schema}.control), (SELECT commits FROM ONLY {schema}.control),
                (SELECT generation FROM ONLY {schema}.base_position) >= $1
            """);
        read.Parameters.AddWithValue(Volatile.Read(ref _confirmedBase));
        return await target.ReadAnswerAsync(read, static async (reader, driving) =>
        {
            await reader.ReadAsync(driving).ConfigureAwait(false);
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4))
            {
                return (0L, default(Counters), false);
            }

            return (reader.GetInt64(0), ((ulong)reader.GetDecimal(1), reader.GetInt64(2), reader.GetInt64(3)), reader.GetBoolean(4));
        }, token).ConfigureAwait(false);
    }

    // For a transaction of the base: raises an error unless this session holds the leadership, then until COMMIT, and the store
    // holds every commit, since this connection may be the first to meet a store that lost one. The control row is not locked,
    // or every commit would wait for the save: while the number stands, its count only grows.
    private NpgsqlBatchCommand Leader()
    {
        var leader = new NpgsqlBatchCommand($"""
            WITH held AS (SELECT number FROM ONLY {schema}.leadership WHERE number = $1 FOR SHARE)
            SELECT 0 FROM held
            HAVING CASE WHEN count(*) = 1 AND (SELECT commits FROM ONLY {schema}.control) >= $2 THEN false
                ELSE ('another master leads this store, or it lost a commit: ' || count(*))::integer = 0 END
            """);
        leader.Parameters.AddWithValue(leadershipNumber);
        leader.Parameters.AddWithValue(Volatile.Read(ref _stored.Commits));
        return leader;
    }

    // In a turn of the maintenance connection, or at the open: advances the count of the transactions of the base, holds its row
    // until COMMIT, and raises an error when the count is not the one confirmed. This alone decides that the next turn comes
    // after everything a call given up can still do: its connection waits for a transaction that is open there and advances the
    // count (CountConnectionAsync), and one that comes later finds another count and changes nothing. A call reads the count
    // before the look at its token with which it is sent, so that it never has that of a later turn.
    private NpgsqlBatchCommand Count()
    {
        var count = Checked("base_position", 1, $"""
            UPDATE ONLY {schema}.base_position SET generation = generation + 1 WHERE generation = $1
            """);
        count.Parameters.AddWithValue(Volatile.Read(ref _confirmedBase));
        return count;
    }

    // Once the transaction that Count advanced is confirmed. One whose reply was lost is counted by the next connection, and so
    // is one that was given up: one more would stand above what the store holds. The end of the call has looked at the token
    // already (StoreConnection.EndAsync), but the token can fire, and the next turn count, between that look and this one.
    private void Counted(CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _confirmedBase, _confirmedBase + 1);
        }
    }

    // The first transaction of a new maintenance connection, in its turn: advances the count and reads it. It checks the
    // leadership, so that a superseded master never shuts out the connection of the master that leads, and that the store holds
    // every transaction of the base: a checkpoint copies only what changed since what was confirmed and forgets what it saved,
    // so on a store that lost some of it, it would save too little. It writes no row of the base, so it does not check the
    // commits (Leader). It waits for a base transaction still open on the server, at most MaintenanceLockTimeout. When it was
    // given up itself and comes late, it advances the count once more: the next transaction of the base then fails, and the one
    // after that has a connection that counted again.
    private async ValueTask CountConnectionAsync(StoreConnection opened, CancellationToken token)
    {
        var next = new NpgsqlCommand($"""
            WITH held AS (SELECT number FROM ONLY {schema}.leadership WHERE number = $1 FOR SHARE)
            UPDATE ONLY {schema}.base_position SET generation = generation + 1
            WHERE (SELECT count(*) FROM held) = 1 AND generation >= $2
            RETURNING generation
            """);
        next.Parameters.AddWithValue(leadershipNumber);
        next.Parameters.AddWithValue(Volatile.Read(ref _confirmedBase));
        if (await opened.ChangeAsync(next, token).ConfigureAwait(false) is not long counted)
        {
            throw LeadershipLost();
        }

        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref _confirmedBase, counted);
        }
    }
}
