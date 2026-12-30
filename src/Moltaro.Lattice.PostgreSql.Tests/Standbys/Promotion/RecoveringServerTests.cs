using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Promotion;

// A standby that is not promoted yet answers reads and gives locks, and may not show everything it has received. No session
// leads a store there. The connection string may or may not ask the driver for the primary.
public sealed class RecoveringServerTests
{
    // The questions of a server in recovery and the promotion together; the master has as long for its store to come back.
    private static readonly TimeSpan Bound = 3 * TestWait.Bound;

    [PostgreSqlFact]
    public async Task No_session_leads_on_a_standby_and_a_master_goes_on_without_a_new_open_once_it_is_promoted()
    {
        using var limit = new CancellationTokenSource(Bound);
        await using var pair = await StreamingPair.StartAsync();
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var any = await Leader.StartAsync(pair, primary: false, limit.Token);
        await using var primary = await Leader.StartAsync(pair, primary: true, limit.Token);
        await pair.First.KillAsync();

        await any.ExpectRefusedAsync(limit.Token);
        await primary.ExpectRefusedAsync(limit.Token);

        await pair.PromoteAsync();
        await any.ExpectGoesOnAsync(limit.Token);
        await primary.ExpectGoesOnAsync(limit.Token);
    }

    // A session and a master, each with a store of its own and one write in it.
    private sealed class Leader(string name, LatticePostgreSqlProvider provider, ILatticePersistenceSession session, ILatticeDatabase master)
        : IAsyncDisposable
    {
        private readonly ILatticeSet _items = master.Set("Item");
        private Task? _write;

        public static async Task<Leader> StartAsync(StreamingPair pair, bool primary, CancellationToken token)
        {
            var name = primary ? "primary" : "any";
            var connection = pair.ConnectionString(primary);
            var master = await LatticeDatabase.OpenAsync(Options(connection, $"{name}_master", recovery: Bound), token);
            var provider = new LatticePostgreSqlProvider(connection, $"{name}_session");
            var leader = new Leader(name, provider, await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, token), master);
            await leader.CommitAsync(1, token);
            await leader._items.InsertAsync(Item(leader._items, 1, 1), cancellationToken: token);
            return leader;
        }

        // A write of the master, and three questions, so that none changes what the next one is answered.
        public async Task ExpectRefusedAsync(CancellationToken token)
        {
            _write = _items.InsertAsync(Item(_items, 2, 2), cancellationToken: token).AsTask();
            for (var question = 0; question < 3; question++)
            {
                ExpectUnavailable("session", await Record.ExceptionAsync(() => session.ConfirmLeadershipAsync(token).AsTask()));
                ExpectUnavailable("open", await Record.ExceptionAsync(() => provider.OpenAsync(null, AnyCatalog.Accepted, 0, token).AsTask()));
            }

            Assert.False(_write.IsCompleted, $"{name}: the write ended before the promotion.");
        }

        public async Task ExpectGoesOnAsync(CancellationToken token)
        {
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await CommitAsync(2, token);
            await _write!.WaitAsync(token);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Equal([1, 2], _items.Enumerate().Select(item => item.Get<int>("Product")).Order());
        }

        // Neither end may replace the failure of the test: a release over a connection to the killed server fails. A release that only the
        // bound ends is therefore seen by nobody.
        public async ValueTask DisposeAsync()
        {
            using var closing = new CancellationTokenSource(TestWait.Bound);
            await Record.ExceptionAsync(() => master.DisposeAsync().AsTask());
            await Record.ExceptionAsync(() => session.CloseAsync(closing.Token).AsTask());
        }

        private async Task CommitAsync(byte write, CancellationToken token) =>
            Assert.Equal((ulong)write, await session.CommitAsync(write - 1UL, write, new[] { write },
                new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

        private void ExpectUnavailable(string who, Exception? told) =>
            Assert.True(told is LatticeException { Error: LatticeErrorEnum.Unavailable },
                $"{name}: the {who} was told {told?.ToString() ?? "that it leads"} on a server in recovery.");
    }
}
