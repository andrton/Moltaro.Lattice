using System.Buffers;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;

// Everything of a commit or of a save of the base is stored or nothing is (ILatticePersistenceSession), whichever
// statement of its transaction the server refuses. Above the large size each statement is followed by a Sync of its
// own, so the statements after the refused one still run: each of them would commit alone if the refusal left no
// transaction open, as the refusal of BEGIN does. The refusal is a syntax error that a proxy puts into the statement.
public sealed class SpoiledStatementProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const int Large = Transfer.LargeGroupBytes + Transfer.Margin;

    [PostgreSqlTheory]
    [InlineData("commit_group", 8)]
    [InlineData("commit_value", 1)]
    public async Task A_large_group_whose_BEGIN_the_server_refuses_stores_nothing(string store, int operations)
    {
        await using var proxy = new SpoilingProxy(database.ConnectionString);
        var session = await OpenAsync(proxy, store);
        var before = await StoredAsync(store);

        proxy.Arm(1);
        var failure = await Record.ExceptionAsync(() => CommitAsync(session, operations));

        Assert.Equal("BEGIN", proxy.Spoiled);
        await Record.ExceptionAsync(() => session.CloseAsync(CancellationToken.None).AsTask());
        Assert.Equal(before, await StoredAsync(store));
        Assert.IsType<LatticeException>(failure);
    }

    [PostgreSqlTheory]
    [InlineData("save_batch", 8)]
    [InlineData("save_image", 1)]
    public async Task A_large_save_of_the_base_whose_BEGIN_the_server_refuses_stores_nothing(string store, int roots)
    {
        await using var proxy = new SpoilingProxy(database.ConnectionString);
        var session = await OpenAsync(proxy, store);
        await session.SaveBaseAsync(default, new[] { Root(100, 1) }, ProgressReports.Ignored, CancellationToken.None);
        var before = await StoredAsync(store);

        proxy.Arm(1);
        var failure = await Record.ExceptionAsync(() => SaveAsync(session, roots));

        Assert.Equal("BEGIN", proxy.Spoiled);
        await Record.ExceptionAsync(() => session.CloseAsync(CancellationToken.None).AsTask());
        Assert.Equal(before, await StoredAsync(store));
        Assert.IsType<LatticeException>(failure);
    }

    // Each statement after BEGIN in turn, COMMIT the last, until the call has no statement left to refuse and succeeds.
    [PostgreSqlTheory]
    [InlineData("later_commit", false)]
    [InlineData("later_save", true)]
    public async Task A_large_call_with_any_later_statement_refused_stores_nothing_reports_Unavailable_and_succeeds_when_it_is_sent_again(
        string store, bool save)
    {
        await using var proxy = new SpoilingProxy(database.ConnectionString);
        var session = await OpenAsync(proxy, store);
        await session.SaveBaseAsync(default, new[] { Root(100, 1) }, ProgressReports.Ignored, CancellationToken.None);
        var before = await StoredAsync(store);
        var refused = new List<string>();

        while (true)
        {
            proxy.Arm(refused.Count + 2);
            var failure = await Record.ExceptionAsync(() => save ? SaveAsync(session, 8) : CommitAsync(session, 8));
            if (proxy.Spoiled is not { } statement)
            {
                Assert.Null(failure);
                break;
            }

            refused.Add(statement);
            Assert.Equal(before, await StoredAsync(store));
            var error = Assert.IsType<LatticeException>(failure).Error;

            // The check of the leadership, first after BEGIN, is the provider's one evidence that another master leads.
            Assert.True(error == LatticeErrorEnum.Unavailable || (save && refused.Count == 1 && error == LatticeErrorEnum.LeadershipLost),
                $"With its statement {refused.Count + 1}, {statement}, refused the call reported {error}.");
        }

        Assert.True(refused.Count >= 4 && refused[^1] == "COMMIT", $"The statements refused were {string.Join(", ", refused)}.");
        Assert.NotEqual(before, await StoredAsync(store));
        await session.CloseAsync(CancellationToken.None);
    }

    private static async Task<ILatticePersistenceSession> OpenAsync(SpoilingProxy proxy, string store) =>
        await new LatticePostgreSqlProvider(proxy.ConnectionString, store).OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, CancellationToken.None);

    private static Task CommitAsync(ILatticePersistenceSession session, int operations)
    {
        var group = Enumerable.Range(1, operations).Select(n => new LatticePersistenceDecision(
            ProviderWrites.Admission((byte)n), new byte[] { 1 }, new ReadOnlySequence<byte>(new byte[Large / operations]))).ToArray();
        return session.CommitAsync(0, operations, new byte[] { 2 }, group, ProgressReports.Ignored, CancellationToken.None).AsTask().WaitAsync(TestWait.Bound);
    }

    // Removes the root the store holds and saves others.
    private static Task SaveAsync(ILatticePersistenceSession session, int roots) =>
        session.SaveBaseAsync(new long[] { 100 }, Enumerable.Range(1, roots).Select(n => Root(n, Large / roots)).ToArray(),
            ProgressReports.Ignored, CancellationToken.None).AsTask().WaitAsync(TestWait.Bound);

    private static LatticeSavedRoot Root(int id, int bytes) => new(1, new[] { (byte)id }, id, new ReadOnlySequence<byte>(new byte[bytes]));

    // What the store holds of commits and of the base. The generation of the base, which each new connection of the
    // maintenance takes in a transaction of its own, is no part of a save.
    private async Task<string> StoredAsync(string store)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand($"""
            SELECT format('receipts %s, journal %s, control %s, base %s, position %s',
                (SELECT count(*) FROM {store}.receipts), (SELECT count(*) FROM {store}.journal),
                (SELECT string_agg(c::text, ' ') FROM {store}.control c),
                (SELECT string_agg(b.root_id::text, ' ' ORDER BY b.root_id) FROM {store}.base b),
                (SELECT string_agg(p.sequence::text, ' ') FROM {store}.base_position p))
            """, connection);
        return (string)(await read.ExecuteScalarAsync())!;
    }
}
