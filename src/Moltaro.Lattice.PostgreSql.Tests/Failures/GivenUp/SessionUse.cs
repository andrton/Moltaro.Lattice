using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// What a session is used for after it gave a call up, to show that it still leads its store.
internal static class SessionUse
{
    // Asks beside a call whose connection the driver has not let go yet. On a thread of its own: that driver holds whoever ends
    // the connection, and a session that does so in this call would hold the test without an end.
    public static async Task ConfirmBesideAsync(ILatticePersistenceSession session, string otherwise, CancellationToken token)
    {
        var question = OwnThread.Run(() => ProviderFailures.ConfirmAsync(session, token));
        Assert.Null(await Eventually.EndsAsync(question));
        Assert.True(await question, otherwise);
    }

    // The commit of one write after so many that the store holds.
    public static async Task CommitNextAsync(ILatticePersistenceSession session, int sequence, CancellationToken token)
    {
        var decision = ProviderWrites.Success(ProviderWrites.Admission((byte)(sequence + 1)));
        Assert.Equal((ulong)sequence + 1, await session.CommitAsync((ulong)sequence, sequence + 1, new byte[] { 2 }, new[] { decision },
            ProgressReports.Ignored, token));
    }

    // The process of the server whose session holds the store.
    public static Task<int> LeaderAsync(PostgreSqlContainer server, string store) =>
        server.AskAsync<int>(PostgreSqlDatabase.StoreLockBackend.Replace("$1", $"'{store}'", StringComparison.Ordinal));
}
