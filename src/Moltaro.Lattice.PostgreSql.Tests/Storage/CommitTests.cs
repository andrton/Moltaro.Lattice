using System.Buffers;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

public sealed class CommitTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_skipped_receipt_or_unrelated_unique_violation_fails_the_group_and_preserves_the_prior_state(
        bool skipReceipt)
    {
        var name = skipReceipt ? "skipped_receipt" : "unique_time";
        var provider = database.Provider(name);
        var admissions = new[] { ProviderWrites.Admission(1), ProviderWrites.Admission(2) };
        var group = admissions.Select(ProviderWrites.Success).ToArray();
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token));
            if (skipReceipt)
            {
                await ExecuteAsync($"""
                    CREATE FUNCTION {name}.skip() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN
                        RETURN NULL;
                    END $$;
                    CREATE TRIGGER skip_receipt BEFORE INSERT ON {name}.receipts
                        FOR EACH ROW WHEN (NEW.operation_id = '{admissions[1].OperationId}')
                        EXECUTE FUNCTION {name}.skip()
                    """, token);
            }
            else
            {
                await ExecuteAsync($"ALTER TABLE {name}.receipts ADD UNIQUE (admitted_at)", token);
            }

            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(0, 2, new byte[] { 2 }, group, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, session.HeadAtOpen.Sequence);
            Assert.Equal(0L, session.HeadAtOpen.LastRootId);
            Assert.Equal(new byte[] { 1 }, session.HeadAtOpen.AdmissionState.ToArray());
            foreach (var admission in admissions)
            {
                Assert.Null(await session.FindReceiptAsync(admission.OperationId, token));
            }

            Assert.Equal(0L, await CountAsync($"SELECT count(*) FROM {name}.journal", token));
        });
    }

    [PostgreSqlFact]
    public async Task Repeating_the_first_id_after_a_full_group_is_refused_before_the_store_changes()
    {
        var provider = database.Provider("late_duplicate");
        var admissions = Enumerable.Range(1, 32).Select(value => ProviderWrites.Admission((byte)value)).ToArray();
        var group = admissions.Select(ProviderWrites.Success).ToArray();
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                session.CommitAsync(0, 33, new byte[] { 2 }, group.Append(group[0]).ToArray(), ProgressReports.Ignored, token).AsTask());
            var refusal = group[0] with { Effects = null };
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                session.CommitAsync(0, 32, new byte[] { 2 }, group.Append(refusal).ToArray(), ProgressReports.Ignored, token).AsTask());
            Assert.Equal(32ul, await session.CommitAsync(0, 32, new byte[] { 3 }, group, ProgressReports.Ignored, token));
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, (session, _) =>
        {
            Assert.Equal(32ul, session.HeadAtOpen.Sequence);
            Assert.Equal(new byte[] { 3 }, session.HeadAtOpen.AdmissionState.ToArray());
            return Task.CompletedTask;
        });
    }

    [PostgreSqlFact]
    public async Task A_full_group_assigns_the_last_positions_in_decision_order_across_refusals_and_split_entries()
    {
        var provider = database.Provider("last_group");
        var group = new LatticePersistenceDecision[32];
        var payload = new byte[2 * 1024 * 1024 + 1];
        new Random(1).NextBytes(payload);
        for (var index = 0; index < group.Length; index++)
        {
            var value = (byte)(index + 1);
            var time = DateTimeOffset.UnixEpoch.AddTicks(value);
            // Neither ascending nor descending ID order can stand in for the decision order.
            var suffix = (byte)((index + 16) % group.Length + 1);
            var admission = ProviderWrites.Admission(suffix) with { AdmittedAt = time, ExpiresAt = time.AddTicks(value) };
            ReadOnlySequence<byte>? effects = index switch
            {
                0 or 15 or 31 => null,
                1 => JournalSegment.Pair(payload, [0, 255]),
                2 => ReadOnlySequence<byte>.Empty,
                3 => JournalSegment.Pair([], [3, 4]),
                _ => new ReadOnlySequence<byte>(new byte[] { value }),
            };
            group[index] = new LatticePersistenceDecision(admission, new byte[] { value, 0 }, effects);
        }

        const ulong start = ulong.MaxValue - 29;
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token));
            await ExecuteAsync($"UPDATE last_group.control SET sequence = {start}", token);
            var overflow = group.ToArray();
            overflow[0] = overflow[0] with { Effects = ReadOnlySequence<byte>.Empty };
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(start, 1, new byte[] { 2 }, overflow, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(start, session.HeadAtOpen.Sequence);
            Assert.Equal(0L, session.HeadAtOpen.LastRootId);
            Assert.Equal(new byte[] { 1 }, session.HeadAtOpen.AdmissionState.ToArray());
            Assert.Equal(ulong.MaxValue, await session.CommitAsync(start, 1, new byte[] { 3 }, group, ProgressReports.Ignored, token));
        });

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(ulong.MaxValue, session.HeadAtOpen.Sequence);
            Assert.Equal(1L, session.HeadAtOpen.LastRootId);
            var sequence = start;
            foreach (var decision in group)
            {
                var admission = decision.Admission;
                var saved = await session.FindReceiptAsync(admission.OperationId, token);
                Assert.True(saved.HasValue);
                var receipt = saved.Value;
                Assert.Equal(admission.AdmittedAt, receipt.Admission.AdmittedAt);
                Assert.Equal(admission.ExpiresAt, receipt.Admission.ExpiresAt);
                Assert.Equal(admission.Fingerprint.ToArray(), receipt.Admission.Fingerprint.ToArray());
                Assert.Equal(decision.Outcome.ToArray(), receipt.Outcome.ToArray());
                if (decision.Effects.HasValue)
                {
                    Assert.Equal(LatticeOperationStateEnum.Committed, receipt.State);
                    Assert.Equal(++sequence, receipt.Sequence);
                }
                else
                {
                    Assert.Equal(LatticeOperationStateEnum.Rejected, receipt.State);
                    Assert.Null(receipt.Sequence);
                }
            }

            await using var entries = session.ReadJournalAsync(start, ulong.MaxValue, token).GetAsyncEnumerator();
            sequence = start;
            foreach (var decision in group)
            {
                if (decision.Effects is { } effects)
                {
                    Assert.True(await entries.MoveNextAsync());
                    Assert.Equal(++sequence, entries.Current.Sequence);
                    Assert.Equal(decision.Admission.OperationId, entries.Current.OperationId);
                    Assert.Equal(effects.ToArray(), entries.Current.Effects.ToArray());
                }
            }

            Assert.False(await entries.MoveNextAsync());
        });
    }

    [PostgreSqlFact]
    public async Task A_large_refusal_keeps_its_complete_outcome_and_the_positions_on_both_sides()
    {
        var provider = database.Provider("large_outcome");
        var admissions = Enumerable.Range(1, 5).Select(value => ProviderWrites.Admission((byte)value)).ToArray();
        var group = admissions.Select(ProviderWrites.Success).ToArray();
        var outcome = new byte[2 * 1024 * 1024 + 1];
        new Random(2).NextBytes(outcome);
        group[2] = group[2] with { Effects = null, Outcome = outcome };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(4ul, await session.CommitAsync(0, 4, new byte[] { 1 }, group, ProgressReports.Ignored, token));
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            ulong?[] positions = [1, 2, null, 3, 4];
            for (var index = 0; index < group.Length; index++)
            {
                var decision = group[index];
                var receipt = await session.FindReceiptAsync(decision.Admission.OperationId, token);
                Assert.True(receipt.HasValue);
                Assert.Equal(positions[index], receipt.Value.Sequence);
                Assert.Equal(decision.Outcome.ToArray(), receipt.Value.Outcome.ToArray());
            }
        });
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_skipped_refusal_receipt_or_journal_row_rolls_back_all_other_members(bool refusal)
    {
        var name = refusal ? "skipped_refusal" : "short_insert";
        var provider = database.Provider(name);
        var admissions = Enumerable.Range(1, 33).Select(value => ProviderWrites.Admission((byte)value)).ToArray();
        var group = admissions.Select(ProviderWrites.Success).ToArray();
        group[^1] = group[^1] with { Effects = null, Outcome = new byte[] { 4 } };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token));
            var skipped = refusal
                ? $"BEFORE INSERT ON {name}.receipts FOR EACH ROW WHEN (NEW.operation_id = '{admissions[^1].OperationId}')"
                : $"BEFORE INSERT ON {name}.journal FOR EACH ROW WHEN (NEW.sequence = 17)";
            await ExecuteAsync($"""
                CREATE FUNCTION {name}.skip() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RETURN NULL;
                END $$;
                CREATE TRIGGER skip_row {skipped} EXECUTE FUNCTION {name}.skip()
                """, token);

            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(0, 32, new byte[] { 2 }, group, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, session.HeadAtOpen.Sequence);
            Assert.Equal(0L, session.HeadAtOpen.LastRootId);
            Assert.Equal(new byte[] { 1 }, session.HeadAtOpen.AdmissionState.ToArray());
            foreach (var admission in admissions)
            {
                Assert.Null(await session.FindReceiptAsync(admission.OperationId, token));
            }

            Assert.Equal(0L, await CountAsync($"SELECT count(*) FROM {name}.journal", token));
        });
    }

    [PostgreSqlFact]
    public async Task Missing_admission_state_cannot_reset_a_store_with_only_rejected_receipts()
    {
        var provider = database.Provider("lost_rejection");
        var refusal = new LatticePersistenceDecision(ProviderWrites.Admission(1), new byte[] { 2 }, null);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, new[] { refusal }, ProgressReports.Ignored, token));
            await ExecuteAsync("UPDATE lost_rejection.control SET admission_state = ''", token);
        }, create: true);

        var failure = await Assert.ThrowsAsync<LatticeException>(() => provider.OpenAsync(null, AnyCatalog.Accepted, 0, default).AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leadership_is_locked_through_commit_and_a_lost_reply_takes_precedence_over_cancellation(bool interrupt)
    {
        var name = $"held_{interrupt}".ToLowerInvariant();
        var provider = database.Provider(name);
        var admission = ProviderWrites.Admission(1);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            // The deferred trigger can run only after COMMIT arrives at PostgreSQL.
            await using var observer = new NpgsqlConnection(database.ConnectionString);
            await SystemPort.AskAsync(() => observer.OpenAsync(token));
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
            var commit = session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(admission) }, ProgressReports.Ignored, attempt.Token)
                .AsTask();
            try
            {
                await using var waiting = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT FROM pg_locks WHERE locktype = 'advisory'
                      AND objid = 403925 AND NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))
                    """, observer);
                while (await waiting.ExecuteScalarAsync(token) is not true)
                {
                    Assert.False(commit.IsCompleted);
                }

                await using var replace = new NpgsqlCommand($"SELECT number FROM {name}.leadership FOR UPDATE NOWAIT", observer);
                var blocked = await Assert.ThrowsAsync<PostgresException>(() => replace.ExecuteScalarAsync(token));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
                if (interrupt)
                {
                    attempt.Cancel();
                    var lost = await Assert.ThrowsAsync<LatticeException>(() => commit.WaitAsync(token));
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
                Assert.Equal(1ul, await commit);
            }
        }, create: true);
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_commit_refuses_a_superseded_leader_before_changing_the_store(bool empty)
    {
        var name = empty ? "state_fence" : "commit_fence";
        var provider = database.Provider(name);
        var first = ProviderWrites.Admission(1);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token));
            await ExecuteAsync($"UPDATE {name}.leadership SET number = number + 1", token);
            LatticePersistenceDecision[] group = empty ? [] : [ProviderWrites.Success(first)];
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(0, group.Length, new byte[] { 2 }, group, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.LeadershipLost, failure.Error);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, session.HeadAtOpen.Sequence);
            Assert.Equal(0L, session.HeadAtOpen.LastRootId);
            Assert.Equal(new byte[] { 1 }, session.HeadAtOpen.AdmissionState.ToArray());
            Assert.Null(await session.FindReceiptAsync(first.OperationId, token));
        });
    }

    [PostgreSqlFact]
    public async Task A_storage_failure_in_a_group_leaves_no_receipt_entry_or_state_and_advances_neither_counter()
    {
        var provider = database.Provider("interrupted");
        var first = ProviderWrites.Admission(1);
        var second = ProviderWrites.Admission(2);
        var group = new[] { ProviderWrites.Success(first), ProviderWrites.Success(second) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token));
            await ExecuteAsync("ALTER TABLE interrupted.journal ADD CONSTRAINT stop CHECK (sequence <> 2)", token);
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(0, 2, new byte[] { 2 }, group, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            await ExecuteAsync("ALTER TABLE interrupted.journal DROP CONSTRAINT stop", token);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, session.HeadAtOpen.Sequence);
            Assert.Equal(0L, session.HeadAtOpen.LastRootId);
            Assert.Equal(new byte[] { 1 }, session.HeadAtOpen.AdmissionState.ToArray());
            foreach (var decision in group)
            {
                Assert.Null(await session.FindReceiptAsync(decision.Admission.OperationId, token));
            }

            Assert.Equal(0L, await CountAsync("SELECT count(*) FROM interrupted.journal", token));
            Assert.Equal(2ul, await session.CommitAsync(0, 2, new byte[] { 3 }, group, ProgressReports.Ignored, token));
        });
    }

    [PostgreSqlFact]
    public async Task The_last_unsigned_position_can_commit_once_and_the_next_one_cannot_wrap()
    {
        var provider = database.Provider("sequence_limit");
        var first = ProviderWrites.Admission(1);
        var second = ProviderWrites.Admission(2);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token));
            // Advance the control row directly to reach the final two positions without a full history.
            await ExecuteAsync("UPDATE sequence_limit.control SET sequence = 18446744073709551614", token);
        }, create: true);

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(ulong.MaxValue - 1, session.HeadAtOpen.Sequence);
            var last = new[] { ProviderWrites.Success(first) };
            Assert.Equal(ulong.MaxValue, await session.CommitAsync(ulong.MaxValue - 1, long.MaxValue, new byte[] { 2 }, last, ProgressReports.Ignored, token));
            var failure = await Assert.ThrowsAsync<LatticeException>(() => session.CommitAsync(
                ulong.MaxValue, long.MaxValue, new byte[] { 3 }, new[] { ProviderWrites.Success(second) }, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        });

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(ulong.MaxValue, session.HeadAtOpen.Sequence);
            Assert.Equal(long.MaxValue, session.HeadAtOpen.LastRootId);
            Assert.Equal(new byte[] { 2 }, session.HeadAtOpen.AdmissionState.ToArray());
            var saved = await session.FindReceiptAsync(first.OperationId, token);
            Assert.Equal(ulong.MaxValue, saved?.Sequence);
            Assert.Null(await session.FindReceiptAsync(second.OperationId, token));
            await using var entries = session.ReadJournalAsync(ulong.MaxValue - 1, ulong.MaxValue, token).GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(ulong.MaxValue, entries.Current.Sequence);
            Assert.False(await entries.MoveNextAsync());
        });
    }

    [PostgreSqlFact]
    public async Task Each_journal_payload_stays_complete_until_the_next_move_across_fragment_boundaries()
    {
        var provider = database.Provider("borrowed_entries");
        const int boundary = 64 * 1024;
        int[] lengths = [boundary - 1, boundary, 3, 0, boundary + 1, 1];
        var decisions = new LatticePersistenceDecision[lengths.Length];
        var random = new Random(11);
        for (var index = 0; index < lengths.Length; index++)
        {
            var bytes = new byte[lengths[index]];
            random.NextBytes(bytes);
            decisions[index] = new LatticePersistenceDecision(ProviderWrites.Admission((byte)(index + 1)),
                new byte[] { 1 }, new ReadOnlySequence<byte>(bytes));
        }

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            var end = (ulong)decisions.Length;
            Assert.Equal(end, await session.CommitAsync(0, 1, new byte[] { 1 }, decisions, ProgressReports.Ignored, token));
            await using (var entries = session.ReadJournalAsync(0, end, token).GetAsyncEnumerator())
            {
                foreach (var decision in decisions)
                {
                    Assert.True(await entries.MoveNextAsync());
                    var entry = entries.Current;
                    await Task.Yield();
                    Assert.Equal(decision.Admission.OperationId, entry.OperationId);
                    Assert.Equal(decision.Effects!.Value.ToArray(), entry.Effects.ToArray());
                }

                Assert.False(await entries.MoveNextAsync());
            }

            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var scan = session.ReadJournalAsync(0, end, interrupted.Token).GetAsyncEnumerator();
            Assert.True(await scan.MoveNextAsync());
            interrupted.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.MoveNextAsync().AsTask());
        }, create: true);
    }

    [PostgreSqlTheory]
    [InlineData("short_field", "substring(effects from 1 for 65535)")]
    [InlineData("long_field", "effects || decode('01', 'hex')")]
    public async Task A_short_or_overlong_field_cannot_replay_as_a_complete_entry(string name, string damage)
    {
        var provider = database.Provider(name);
        var decisions = new[] { ProviderWrites.Admission(1), ProviderWrites.Admission(2) }
            .Select(ProviderWrites.Success).ToArray();
        decisions[1] = decisions[1] with { Effects = new ReadOnlySequence<byte>(new byte[64 * 1024]) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(2ul, await session.CommitAsync(0, 1, new byte[] { 1 }, decisions, ProgressReports.Ignored, token));
            await ExecuteAsync($"UPDATE {name}.journal SET effects = {damage} WHERE sequence = 2", token);
            await using var entries = session.ReadJournalAsync(0, 2, token).GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(1ul, entries.Current.Sequence);
            var failure = await Assert.ThrowsAsync<LatticeException>(() => entries.MoveNextAsync().AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }, create: true);
    }

    [PostgreSqlTheory]
    [InlineData("gap", "DELETE FROM gap.journal WHERE sequence = 1")]
    [InlineData("short_tail", "DELETE FROM short_tail.journal WHERE sequence = 2")]
    [InlineData("short_entry", "UPDATE short_entry.journal SET effects = '' WHERE sequence = 1")]
    public async Task Missing_or_truncated_entries_fail_the_requested_interval(string name, string damage)
    {
        var provider = database.Provider(name);
        var group = new[] { ProviderWrites.Success(ProviderWrites.Admission(1)), ProviderWrites.Success(ProviderWrites.Admission(2)) };
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(2ul, await session.CommitAsync(0, 2, new byte[] { 1 }, group, ProgressReports.Ignored, token));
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
        await SystemPort.AskAsync(() => connection.OpenAsync(token));
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<long> CountAsync(string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync(token));
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }
}
