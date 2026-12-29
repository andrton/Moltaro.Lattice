using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// A commit whose wait for the required standby is cancelled stands on the first server alone. PostgreSQL gives a warning and
// then the answer of an ordinary success. No call of a session takes that answer for a success.
[Collection<SharedPairCollection>]
public sealed class CancelledWaitTests(SharedPair shared)
{
    // The driver waits this long for the end of its cancel request, and the call with it: far above what a commit takes.
    private const int CancelSeconds = 5;

    [PostgreSqlTheory]
    [InlineData("commit", 1, EndOfWaitEnum.ByItsToken)]
    [InlineData("commit", 5, EndOfWaitEnum.ByItsToken)]
    [InlineData("removal", 0, EndOfWaitEnum.ByItsToken)]
    [InlineData("save", 1, EndOfWaitEnum.ByItsToken)]
    [InlineData("save", 5, EndOfWaitEnum.ByItsToken)]
    [InlineData("move", 0, EndOfWaitEnum.ByItsToken)]
    [InlineData("commit", 1, EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("commit", 5, EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("removal", 0, EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("save", 1, EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("save", 5, EndOfWaitEnum.ByAnAdministrator)]
    [InlineData("move", 0, EndOfWaitEnum.ByAnAdministrator)]
    public async Task A_change_whose_wait_for_the_standby_is_cancelled_is_told_as_in_doubt(string change, int halfStatements, EndOfWaitEnum end)
    {
        await using var standby = await RequiredStandby.OfAsync(shared);
        var provider = new LatticePostgreSqlProvider(standby.Pair.First.ConnectionString, $"{change}_{halfStatements}_{end}");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await WaitingCall.PrepareAsync(session, change, token);
            await standby.LeaveAsync();

            var told = await WaitingCall.EndedAsync(standby.Pair, end, limit => StoreChange.SendAsync(session, change, halfStatements, limit), token);

            WaitingCall.ExpectInDoubt(change, told);
        }, create: true);
    }

    [PostgreSqlFact]
    public async Task A_role_that_is_shown_errors_alone_does_not_hide_that_the_wait_of_a_commit_was_cancelled()
    {
        const string Store = "quiet_role";
        await using var standby = await RequiredStandby.OfAsync(shared);
        await standby.Pair.First.ExecuteAsync($"""
            CREATE ROLE {Store} LOGIN SUPERUSER PASSWORD '{Store}';
            ALTER ROLE {Store} SET client_min_messages = error
            """);
        var connection = new NpgsqlConnectionStringBuilder(standby.Pair.First.ConnectionString) { Username = Store, Password = Store };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, Store), async (session, token) =>
        {
            await standby.LeaveAsync();

            var told = await WaitingCall.EndedAsync(standby.Pair, EndOfWaitEnum.ByAnAdministrator,
                limit => StoreChange.SendAsync(session, "commit", 1, limit), token);

            WaitingCall.ExpectInDoubt("commit", told);
        }, create: true);
    }

    // The driver answers the token of the first change with a cancel request, which the proxy holds until the second one waits.
    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    public async Task The_late_cancel_of_an_earlier_change_does_not_end_the_wait_of_a_later_one(string change)
    {
        await using var standby = await RequiredStandby.OfAsync(shared);
        await using var proxy = new NetworkProxy(standby.Pair.First.ConnectionString);

        // Encrypted, the held connection would wait for the answer to its negotiation and never send the cancel request.
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
        {
            Timeout = CancelSeconds,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, $"late_{change}"), async (session, token) =>
        {
            await WaitingCall.PrepareAsync(session, change, token);
            await standby.LeaveAsync();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var first = StoreChange.SendAsync(session, change, 1, attempt.Token);
            await standby.Pair.UntilWaitingAsync(first);
            proxy.HoldNext();
            var cancelling = OwnThread.Run(attempt.Cancel);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The driver sent no cancel request.");
            await standby.ReturnAsync();

            // The standby has confirmed the change, and the call was given up before: it is not told as a success. The session leads
            // after it, and the store holds the change.
            WaitingCall.ExpectInDoubt(change, await Record.ExceptionAsync(() => first));
            await cancelling;
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));

            await standby.LeaveAsync();
            var second = change == "commit" ? CommitAgainAsync(session, token) : StoreChange.SendAsync(session, change, 1, token);
            await standby.Pair.UntilWaitingAsync(second);
            await proxy.ReleaseNextAsync();
            await standby.Pair.UntilWaitingAsync(second);
            Assert.False(second.IsCompleted, $"The second {change} ended while the standby was away.");

            await standby.ReturnAsync();
            await second;
        }, create: true);
    }

    private static async Task CommitAgainAsync(ILatticePersistenceSession session, CancellationToken token) => Assert.Equal(2UL,
        await session.CommitAsync(1, 2, new byte[] { 2 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(2)) }, ProgressReports.Ignored, token));
}
