using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Connections;

// No statement of a batch returns a row (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends"): a
// batch with one that does fails each time it is sent, large or not.
public sealed class BatchRowTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_whose_statement_returns_a_row_is_refused(bool reports)
    {
        await using var connection = await ConnectAsync();
        await using var batch = Batch("SELECT 0");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(connection, batch, reports ? () => { } : null));
        Assert.Equal("A statement of a batch returned a row.", refused.Message);
    }

    // The error barrier makes the server give the row before it falls silent, for longer than the test waits.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_refused_for_its_row_ends_when_its_token_fires_while_the_server_is_silent(bool reports)
    {
        await using var connection = await ConnectAsync();
        await using var batch = Batch("SELECT 0", "SELECT pg_sleep(120)");
        batch.EnableErrorBarriers = true;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        attempt.CancelAfter(TimeSpan.FromSeconds(1));

        var call = connection.ExecuteAsync(batch, reports ? () => { } : null, attempt.Token).AsTask();

        await Assert.ThrowsAsync<InvalidOperationException>(() => call.WaitAsync(TestWait.Bound, TestContext.Current.CancellationToken));
    }

    [PostgreSqlFact]
    public async Task A_batch_whose_statements_return_columns_and_no_row_passes_and_reports_each()
    {
        await using var connection = await ConnectAsync();
        await using var batch = Batch("SELECT 0 WHERE false", "SELECT 0 WHERE false");
        var reports = 0;

        await SendAsync(connection, batch, () => reports++);

        Assert.Equal(2, reports);
    }

    private static NpgsqlBatch Batch(params string[] statements)
    {
        var batch = new NpgsqlBatch();
        foreach (var statement in statements)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(statement));
        }

        return batch;
    }

    private static Task SendAsync(StoreConnection connection, NpgsqlBatch batch, Action? reportProgress) =>
        connection.ExecuteAsync(batch, reportProgress, TestContext.Current.CancellationToken).AsTask();

    private ValueTask<StoreConnection> ConnectAsync() =>
        StoreConnection.ConnectAsync(database.ConnectionString, setup: "", TestContext.Current.CancellationToken);
}
