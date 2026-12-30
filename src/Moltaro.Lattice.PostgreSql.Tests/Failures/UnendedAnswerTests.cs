using System.Buffers;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The network falls silent exactly before the message that ends an answer of the store: the rows have arrived, and
// Npgsql reads that message when it ends the reader, without the token of the call. The call ends by its token all the
// same (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
public sealed class UnendedAnswerTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // By then the driver has read what did arrive of the answer.
    private static readonly TimeSpan _token = TimeSpan.FromSeconds(1);

    private static readonly LatticeSavedRoot[] _roots = [new(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>([1]))];

    [PostgreSqlTheory]
    [InlineData("lookup_found", 1)]
    [InlineData("lookup_absent", 2)]
    public async Task A_lookup_of_a_receipt_ends_by_its_token_and_reports_no_receipt_as_absent(string store, byte operation)
    {
        var failures = await FailuresAsync(store, (_, session, token) =>
            session.FindReceiptsAsync(new[] { ProviderWrites.Admission(operation).OperationId }, token).AsTask());

        Assert.IsType<OperationCanceledException>(Assert.Single(failures));
    }

    [PostgreSqlFact]
    public async Task A_check_of_the_leadership_ends_by_its_token()
    {
        var failures = await FailuresAsync("check", (_, session, token) => session.ConfirmLeadershipAsync(token).AsTask());

        Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(failures));
    }

    // The last answer is that to the transaction with which the session takes its store back, and it may stand. The others change
    // nothing.
    [PostgreSqlFact]
    public async Task A_check_of_the_leadership_on_a_new_connection_ends_by_its_token_whichever_answer_does_not_end()
    {
        var failures = await FailuresAsync("check_again", (_, session, token) => session.ConfirmLeadershipAsync(token).AsTask(),
            async (store, _) => Assert.True(await database.EndLeadershipAsync(store)));

        Assert.True(failures.Count > 1);
        Assert.All(failures.SkipLast(1), failure => Assert.IsAssignableFrom<OperationCanceledException>(failure));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(failures[^1]).Error);
    }

    [PostgreSqlFact]
    public async Task An_open_ends_by_its_token_whichever_answer_does_not_end()
    {
        var failures = await FailuresAsync("open", (provider, _, token) => provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask(),
            (_, session) => session.CloseAsync(CancellationToken.None).AsTask());

        Assert.True(failures.Count > 1);
        Assert.All(failures, failure => Assert.IsAssignableFrom<OperationCanceledException>(failure));
    }

    // The open leaves the answer in which it finds the damage before the end.
    [PostgreSqlFact]
    public async Task An_open_of_a_damaged_store_ends_by_its_token_whichever_answer_does_not_end()
    {
        var failures = await FailuresAsync("damaged", (provider, _, token) => provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask(),
            async (store, session) =>
            {
                await session.CloseAsync(CancellationToken.None);
                await using var connection = new NpgsqlConnection(database.ConnectionString);
                await SystemPort.AskAsync(() => connection.OpenAsync());
                await using var damage = new NpgsqlCommand($"DELETE FROM {store}.base_position", connection);
                await damage.ExecuteNonQueryAsync();
            }, succeeds: false);

        Assert.True(failures.Count > 1);
        Assert.All(failures, Assert.NotNull);
    }

    // It may have removed them.
    [PostgreSqlFact]
    public async Task A_removal_of_receipts_ends_by_its_token()
    {
        var failures = await FailuresAsync("removal", (_, session, token) => session.RemoveReceiptsAsync(0, 1, token).AsTask());

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(Assert.Single(failures)).Error);
    }

    // The save opens the connection of the base. Each ends as a failure or, where only the removal of old partitions was
    // left, as a success.
    [PostgreSqlFact]
    public async Task A_save_and_a_move_of_the_base_end_by_their_token_whichever_answer_does_not_end()
    {
        var failures = await FailuresAsync("base", async (_, session, token) =>
        {
            await session.SaveBaseAsync(default, _roots, ProgressReports.Ignored, token);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
        });

        Assert.True(failures.Count > 1);
    }

    // How the call ended, for each of its answers in turn the end of which did not come; null for a success. Each round has
    // a store of its own that holds the receipt of operation 1, and a session through a proxy of its own. In the last round
    // every answer ends, and the call succeeds or not.
    private async Task<List<Exception?>> FailuresAsync(string name,
        Func<LatticePostgreSqlProvider, ILatticePersistenceSession, CancellationToken, Task> call,
        Func<string, ILatticePersistenceSession, Task>? prepare = null, bool succeeds = true)
    {
        var failures = new List<Exception?>();
        while (true)
        {
            using var bound = new CancellationTokenSource(TestWait.Bound);
            await using var proxy = new NetworkProxy(database.ConnectionString);
            var store = $"{name}_{failures.Count + 1}";
            var provider = new LatticePostgreSqlProvider(proxy.ConnectionString, store);
            var session = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, bound.Token);
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) },
                ProgressReports.Ignored, bound.Token);
            if (prepare is not null)
            {
                await prepare(store, session);
            }

            proxy.HoldEndOfAnswer(failures.Count + 1);
            using var limit = new CancellationTokenSource();
            var called = call(provider, session, limit.Token);
            await Eventually.HoldsAsync(() => called.IsCompleted || proxy.HeldReplies == 1, "The call neither ended nor waited for an answer.");
            if (proxy.HeldReplies == 0)
            {
                Assert.Equal(succeeds, await Record.ExceptionAsync(() => called) is null);
                return failures;
            }

            limit.CancelAfter(_token);
            await Task.WhenAny(called, Task.Delay(TestWait.Bound, bound.Token));
            Assert.True(called.IsCompleted, $"The call went on after its token when answer {failures.Count + 1} did not end.");
            failures.Add(await Record.ExceptionAsync(() => called));
        }
    }
}
