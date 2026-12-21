using System.Buffers;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// A group above the provider's large size shows its progress and keeps every rule of a commit
// (ILatticePersistenceSession.CommitAsync): everything commits or nothing does, an existing receipt fails the group,
// and an outcome the provider cannot know is reported as unknown. The groups are given to the session directly.
public sealed class LargeGroupTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // Operations below the large size, at one value above it, and above it.
    public static TheoryData<string, int, int> Groups => new()
    {
        { "below", 8, Transfer.LargeGroupBytes - Transfer.Margin },
        { "above", 8, Transfer.LargeGroupBytes + Transfer.Margin },
        { "one_value", 1, Transfer.LargeGroupBytes + Transfer.Margin },
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Groups))]
    public async Task A_group_beside_the_large_size_is_stored_as_written(string store, int operations, int bytes)
    {
        var group = Group(1, operations, bytes / operations);

        await ProviderWrites.InSessionAsync(database.Provider($"large_{store}"), async (session, token) =>
        {
            Assert.Equal((ulong)operations, await session.CommitAsync(0, operations, new byte[] { 1 }, group, ProgressReports.Ignored, token));

            var sequence = 0ul;
            await foreach (var entry in session.ReadJournalAsync(0, (ulong)operations, token))
            {
                var decision = group[(int)sequence++];
                Assert.Equal(sequence, entry.Sequence);
                Assert.Equal(decision.Admission.OperationId, entry.OperationId);
                Assert.True(decision.Effects!.Value.ToArray().AsSpan().SequenceEqual(entry.Effects.ToArray()), $"The effects of entry {sequence} differ.");
            }

            Assert.Equal((ulong)operations, sequence);
            Assert.Equal(sequence, (await session.FindReceiptAsync(group[^1].Admission.OperationId, token))?.Sequence);
        }, create: true);
    }

    // A base image is stored as one value, so one image above the large size is the single value larger than it.
    [PostgreSqlTheory]
    [MemberData(nameof(Groups))]
    public async Task Base_images_beside_the_large_size_are_saved_as_written(string store, int images, int bytes)
    {
        var roots = Images(images, bytes);

        await ProviderWrites.InSessionAsync(database.Provider($"large_base_{store}"), async (session, token) =>
        {
            await session.SaveBaseAsync(default, roots, ProgressReports.Ignored, token);

            var saved = new List<byte[]>();
            await foreach (var image in session.ReadBaseAsync(token))
            {
                saved.Add(image.ToArray());
            }

            Assert.Equal(
                roots.Select(root => root.Image.ToArray()).OrderBy(image => image[0]),
                saved.OrderBy(image => image[0]));
        }, create: true);
    }

    // PostgreSQL can refuse BEGIN itself, as it does when the statement is cancelled. What was sent behind it must not
    // commit statement by statement.
    [PostgreSqlTheory]
    [MemberData(nameof(Groups))]
    public async Task A_group_whose_BEGIN_the_store_refuses_reports_Unavailable_and_stores_nothing_and_the_next_commit_succeeds(
        string size, int operations, int bytes)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var store = $"no_begin_{size}";
        var group = Group(1, operations, bytes / operations);

        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token);
            var before = await StoredAsync(store, token);

            proxy.SpoilBegin();
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(0, operations, new byte[] { 2 }, group, ProgressReports.Ignored, token).AsTask());
            Assert.True(proxy.BeginSpoiled);
            Assert.Equal(before, await StoredAsync(store, token));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);

            Assert.Equal((ulong)operations, await session.CommitAsync(0, operations, new byte[] { 2 }, group, ProgressReports.Ignored, token));
        }, create: true);
    }

    [PostgreSqlTheory]
    [MemberData(nameof(Groups))]
    public async Task A_save_of_the_base_whose_BEGIN_the_store_refuses_reports_Unavailable_and_stores_nothing_and_the_next_save_succeeds(
        string size, int images, int bytes)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var store = $"no_begin_base_{size}";
        var roots = Images(images, bytes);

        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async (session, token) =>
        {
            var replaced = new LatticeSavedRoot(1, new byte[] { 255 }, 1_000, new ReadOnlySequence<byte>([1]));
            await session.SaveBaseAsync(default, new[] { replaced }, ProgressReports.Ignored, token);
            var before = await StoredAsync(store, token);

            proxy.SpoilBegin();
            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.SaveBaseAsync(new[] { replaced.RootId }, roots, ProgressReports.Ignored, token).AsTask());
            Assert.True(proxy.BeginSpoiled);
            Assert.Equal(before, await StoredAsync(store, token));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);

            await session.SaveBaseAsync(new[] { replaced.RootId }, roots, ProgressReports.Ignored, token);
        }, create: true);
    }

    [PostgreSqlFact]
    public async Task A_receipt_that_already_exists_in_the_middle_of_a_large_group_reports_Unavailable_and_stores_nothing_of_the_group()
    {
        var existing = Decision(100, 1);
        var group = Group(1, 8, Transfer.LargeGroupBytes / 4);
        group[4] = existing;

        await ProviderWrites.InSessionAsync(database.Provider("large_refused"), async (session, token) =>
        {
            Assert.Equal(1ul, await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { existing }, ProgressReports.Ignored, token));

            var failure = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(1, 8, new byte[] { 2 }, group, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);

            Assert.Null(await session.FindReceiptAsync(group[0].Admission.OperationId, token));
            Assert.Null(await session.FindReceiptAsync(group[^1].Admission.OperationId, token));
            Assert.Equal(1ul, (await session.FindReceiptAsync(existing.Admission.OperationId, token))?.Sequence);
            await foreach (var entry in session.ReadJournalAsync(1, 1, token))
            {
                Assert.Fail($"The journal holds entry {entry.Sequence} of the refused group.");
            }

            // The counters are where the first commit left them.
            Assert.Equal(2ul, await session.CommitAsync(1, 2, new byte[] { 3 }, new[] { Decision(101, 1) }, ProgressReports.Ignored, token));
        }, create: true);
    }

    [PostgreSqlFact]
    public async Task A_connection_that_ends_after_progress_and_before_the_reply_to_COMMIT_reports_IndeterminateOutcome()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var token = TestContext.Current.CancellationToken;
        var session = await new LatticePostgreSqlProvider(proxy.ConnectionString, "large_dropped")
            .OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, token);
        var group = Group(1, 24, Transfer.LargeGroupBytes / 8);

        // From the first progress on, the proxy drops what the server says: the reply to COMMIT never arrives.
        var progressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = session.CommitAsync(0, 24, new byte[] { 1 }, group, () =>
        {
            if (progressed.TrySetResult())
            {
                proxy.DropReplies();
            }
        }, token).AsTask();

        var first = await Task.WhenAny(progressed.Task, commit).WaitAsync(TestWait.Bound);
        Assert.True(first == progressed.Task, "The group committed and its session reported no progress.");
        await Eventually.HoldsAsync(async limit => await ReceiptsAsync("large_dropped", limit) == 24, "The group did not commit.");

        proxy.Cut();
        var failure = await Assert.ThrowsAsync<LatticeException>(() => commit.WaitAsync(TestWait.Bound));

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        await Record.ExceptionAsync(() => session.CloseAsync(token).AsTask());
    }

    // The operations first to first + count - 1, each with effects of the bytes given, of its own value.
    private static LatticePersistenceDecision[] Group(int first, int count, int bytes) =>
        [.. Enumerable.Range(first, count).Select(n => Decision((byte)n, bytes))];

    private static LatticePersistenceDecision Decision(byte n, int bytes) =>
        new(ProviderWrites.Admission(n), new byte[] { n }, new ReadOnlySequence<byte>(Enumerable.Repeat(n, bytes).ToArray()));

    // The roots 1 to count, which carry the bytes given in all.
    private static LatticeSavedRoot[] Images(int count, int bytes) =>
        [.. Enumerable.Range(1, count).Select(n => new LatticeSavedRoot(1, new[] { (byte)n }, n,
            new ReadOnlySequence<byte>(Enumerable.Repeat((byte)n, bytes / count).ToArray())))];

    // What a commit or a save of the base changes in the store: the control row, and what the receipts, the journal and
    // the base hold.
    private async Task<string> StoredAsync(string store, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT concat_ws('; ', (SELECT c::text FROM {store}.control c),
                (SELECT count(*) FROM {store}.receipts) || ' receipts',
                (SELECT count(*) FROM {store}.journal) || ' rows of the journal',
                'base roots ' || (SELECT string_agg(root_id::text, ',' ORDER BY root_id) FROM {store}.base))
            """, connection);
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<long> ReceiptsAsync(string store, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {store}.receipts", connection);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
