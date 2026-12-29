using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Promotion;

// A standby that is not promoted yet answers reads and gives locks, and may not show everything it has received. No session
// leads a store there. The connection string may or may not ask the driver for the primary.
public sealed class RecoveringServerTests
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_session_leads_on_a_standby_and_a_master_goes_on_without_a_new_open_once_it_is_promoted(bool primary)
    {
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        var connection = pair.ConnectionString(primary);
        await using (var master = await LatticeDatabase.OpenAsync(Options(connection, "by_master", recovery: TestWait.Bound)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            var provider = new LatticePostgreSqlProvider(connection, "by_session");
            await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            {
                await CommitAsync(session, 1, token);
                await pair.First.KillAsync();

                var write = items.InsertAsync(Item(items, 2, 2)).AsTask();
                for (var question = 0; question < 3; question++)
                {
                    ExpectUnavailable("The session that asked", await Record.ExceptionAsync(() => session.ConfirmLeadershipAsync(token).AsTask()));
                    ExpectUnavailable("The open", await Record.ExceptionAsync(() => provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask()));
                }

                Assert.False(write.IsCompleted, "The write ended before the promotion.");
                await pair.PromoteAsync();
                Assert.True(await ProviderFailures.ConfirmAsync(session, token));
                await CommitAsync(session, 2, token);
                await write.WaitAsync(token);
                Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            }, create: true);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2 }, await StoredAsync(pair.Second.ConnectionString, "by_master"));
    }

    private static async Task CommitAsync(ILatticePersistenceSession session, byte write, CancellationToken token) =>
        Assert.Equal((ulong)write, await session.CommitAsync(write - 1UL, write, new[] { write },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

    private static void ExpectUnavailable(string who, Exception? told) =>
        Assert.True(told is LatticeException { Error: LatticeErrorEnum.Unavailable },
            $"{who} was told {told?.ToString() ?? "that it leads"} on a server in recovery.");
}
