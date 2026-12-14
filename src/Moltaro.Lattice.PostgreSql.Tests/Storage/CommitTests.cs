using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

public sealed class CommitTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlTheory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Leadership_is_locked_through_commit_and_a_lost_reply_takes_precedence_over_cancellation(
        bool admitting, bool interrupt)
    {
        var name = $"held_{admitting}_{interrupt}".ToLowerInvariant();
        var provider = database.Provider(name);
        var admission = ProviderWrites.Admission(1);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            if (!admitting)
            {
                Assert.True(await session.AdmitAsync(new byte[] { 1 }, new[] { admission }, token));
            }

            // The deferred trigger can run only after COMMIT arrives at PostgreSQL.
            await using var observer = new NpgsqlConnection(database.ConnectionString);
            await observer.OpenAsync(token);
            await using var hold = new NpgsqlCommand($"""
                CREATE FUNCTION {name}.pause() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock(403925);
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER hold_reply AFTER INSERT OR UPDATE ON {name}.receipts
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {name}.pause();
                SELECT pg_advisory_lock(403925)
                """, observer);
            await hold.ExecuteNonQueryAsync(token);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var mutation = MutateAsync();
            try
            {
                await using var waiting = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT FROM pg_locks WHERE locktype = 'advisory'
                      AND objid = 403925 AND NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))
                    """, observer);
                while (await waiting.ExecuteScalarAsync(token) is not true)
                {
                    Assert.False(mutation.IsCompleted);
                }

                await using var replace = new NpgsqlCommand($"SELECT number FROM {name}.leadership FOR UPDATE NOWAIT", observer);
                var blocked = await Assert.ThrowsAsync<PostgresException>(() => replace.ExecuteScalarAsync(token));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
                if (interrupt)
                {
                    attempt.Cancel();
                    var lost = await Assert.ThrowsAsync<LatticeException>(() => mutation.WaitAsync(token));
                    Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, lost.Error);
                }
            }
            finally
            {
                await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(403925)", observer);
                await release.ExecuteNonQueryAsync(token);
            }

            if (!interrupt)
            {
                await mutation;
            }

            async Task MutateAsync()
            {
                if (admitting)
                {
                    Assert.True(await session.AdmitAsync(new byte[] { 1 }, new[] { admission }, attempt.Token));
                }
                else
                {
                    Assert.Equal(1ul, await session.CommitAsync(0, 1, new[] { ProviderWrites.Success(admission) }, attempt.Token));
                }
            }
        }, create: true);
    }

    [PostgreSqlTheory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_mutation_refuses_a_superseded_leader_before_changing_the_store(bool admitting)
    {
        var name = admitting ? "admission_fence" : "commit_fence";
        var provider = database.Provider(name);
        var first = ProviderWrites.Admission(1);
        var other = ProviderWrites.Admission(2);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await session.AdmitAsync(new byte[] { 1 }, new[] { first }, token));
            await ExecuteAsync($"UPDATE {name}.leadership SET number = number + 1", token);
            var failure = await Assert.ThrowsAsync<LatticeException>(async () =>
            {
                if (admitting)
                {
                    await session.AdmitAsync(new byte[] { 2 }, new[] { other }, token);
                }
                else
                {
                    await session.CommitAsync(0, 1, new[] { ProviderWrites.Success(first) }, token);
                }
            });
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, session.HeadAtOpen.Sequence);
            Assert.Equal(0L, session.HeadAtOpen.LastRootId);
            Assert.Equal(new byte[] { 1 }, session.HeadAtOpen.AdmissionState.ToArray());
            var retained = await session.FindReceiptAsync(first.OperationId, token);
            Assert.Equal(LatticeOperationStateEnum.Pending, retained?.State);
            Assert.Null(await session.FindReceiptAsync(other.OperationId, token));
        });
    }

    [PostgreSqlFact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_storage_failure_in_a_group_leaves_no_entries_or_terminal_receipts_and_advances_neither_counter()
    {
        var provider = database.Provider("interrupted");
        var first = ProviderWrites.Admission(1);
        var second = ProviderWrites.Admission(2);
        var group = new[] { ProviderWrites.Success(first), ProviderWrites.Success(second) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await session.AdmitAsync(new byte[] { 1 }, new[] { first, second }, token));
            await ExecuteAsync("ALTER TABLE interrupted.journal ADD CONSTRAINT stop CHECK (sequence <> 2)", token);
            var failure = await Assert.ThrowsAsync<LatticeException>(() => session.CommitAsync(0, 2, group, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            await ExecuteAsync("ALTER TABLE interrupted.journal DROP CONSTRAINT stop", token);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, session.HeadAtOpen.Sequence);
            Assert.Equal(0L, session.HeadAtOpen.LastRootId);
            foreach (var decision in group)
            {
                var retained = await session.FindReceiptAsync(decision.OperationId, token);
                Assert.Equal(LatticeOperationStateEnum.Pending, retained?.State);
            }

            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(token);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM interrupted.journal", connection);
            Assert.Equal(0L, await count.ExecuteScalarAsync(token));
            Assert.Equal(2ul, await session.CommitAsync(0, 2, group, token));
        });
    }

    [PostgreSqlFact(Skip = PersistenceSkip.DurableCommit)]
    public async Task The_last_unsigned_position_can_commit_once_and_the_next_one_cannot_wrap()
    {
        var provider = database.Provider("sequence_limit");
        var first = ProviderWrites.Admission(1);
        var second = ProviderWrites.Admission(2);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await session.AdmitAsync(new byte[] { 1 }, new[] { first, second }, token));
            // Advance the control row directly to reach the final two positions without a full history.
            await ExecuteAsync("UPDATE sequence_limit.control SET sequence = 18446744073709551614", token);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(ulong.MaxValue - 1, session.HeadAtOpen.Sequence);
            var last = new[] { ProviderWrites.Success(first) };
            Assert.Equal(ulong.MaxValue, await session.CommitAsync(ulong.MaxValue - 1, long.MaxValue, last, token));
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(ulong.MaxValue, long.MaxValue, new[] { ProviderWrites.Success(second) }, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        });

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(ulong.MaxValue, session.HeadAtOpen.Sequence);
            Assert.Equal(long.MaxValue, session.HeadAtOpen.LastRootId);
            var saved = await session.FindReceiptAsync(first.OperationId, token);
            Assert.Equal(ulong.MaxValue, saved?.Sequence);
            var pending = await session.FindReceiptAsync(second.OperationId, token);
            Assert.Equal(LatticeOperationStateEnum.Pending, pending?.State);
            await using var entries = session.ReadJournalAsync(ulong.MaxValue - 1, ulong.MaxValue, token).GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(ulong.MaxValue, entries.Current.Sequence);
            Assert.False(await entries.MoveNextAsync());
        });
    }

    [PostgreSqlTheory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData("gap", "DELETE FROM gap.journal WHERE sequence = 1")]
    [InlineData("short_tail", "DELETE FROM short_tail.journal WHERE sequence = 2")]
    [InlineData("short_entry", "UPDATE short_entry.journal SET effects = '' WHERE sequence = 1")]
    public async Task Missing_or_truncated_entries_fail_the_requested_interval(string name, string damage)
    {
        var provider = database.Provider(name);
        var first = ProviderWrites.Admission(1);
        var second = ProviderWrites.Admission(2);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await session.AdmitAsync(new byte[] { 1 }, new[] { first, second }, token));
            var group = new[] { ProviderWrites.Success(first), ProviderWrites.Success(second) };
            Assert.Equal(2ul, await session.CommitAsync(0, 2, group, token));
            await ExecuteAsync(damage, token);
            var failure = await Assert.ThrowsAsync<LatticeException>(async () =>
            {
                await foreach (var entry in session.ReadJournalAsync(0, 2, token))
                {
                    Assert.Equal(1ul, entry.Sequence);
                    Assert.Equal(1L, entry.Effects.Length);
                }
            });
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }, create: true);
    }

    private async Task ExecuteAsync(string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
