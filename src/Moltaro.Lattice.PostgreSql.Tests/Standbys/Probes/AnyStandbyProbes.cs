using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// Two standbys, and a commit waits for any one of them. They leave and return in a random order, and an administrator ends some
// of the waits. The one that received more is promoted, as an administrator has to choose it, and holds what the session was
// told: every write that is done, and none that is not. The seed, which the output names, decides the order; which standby
// confirms a commit first is left to chance.
public sealed class AnyStandbyProbes
{
    private const string Store = "any_standby";
    private const string Other = "other";
    private const int Writes = 40;

    [PostgreSqlTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task What_a_session_was_told_is_true_on_the_standby_that_received_more_when_any_one_of_two_is_required(int seed)
    {
        PairSession.Say($"seed {seed}");
        var random = new Random(seed);
        await using var pair = await StreamingPair.StartAsync();
        await using var third = await pair.First.StartStandbyAsync(Other);
        var standbys = new[] { pair.Second, third };
        var source = await Task.WhenAll(standbys.Select(standby => standby.AskAsync<string>("SHOW primary_conninfo")));
        await pair.RequireAsync($"ANY 1 ({StreamingPair.StandbyName}, {Other})");
        var there = new[] { true, true };
        var done = new HashSet<byte>();
        var connection = new NpgsqlConnectionStringBuilder(pair.First.ConnectionString) { ApplicationName = Store };
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, Store), async (session, token) =>
        {
            for (byte write = 1; write <= Writes; write++)
            {
                if (random.Next(2) == 0)
                {
                    var which = random.Next(2);
                    there[which] = !there[which];
                    await ReceiveAsync(standbys[which], there[which] ? source[which] : "");
                    PairSession.Say($"standby {which} is {(there[which] ? "back" : "away")}");
                }

                var committing = PairSession.CommitAsync(session, (ulong)done.Count, write, token);
                if (!there[0] && !there[1])
                {
                    await pair.UntilWaitingAsync(committing);
                    await (random.Next(2) == 0 ? pair.CancelWaitingAsync() : pair.EndWaitingAsync());
                    var told = await Record.ExceptionAsync(() => committing);
                    Assert.True(told is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome },
                        $"Seed {seed}, write {write}: no standby was there, and the write was told {told?.ToString() ?? "as done"}.");
                    PairSession.Say($"write {write} is in doubt");
                    var back = random.Next(2);
                    there[back] = true;
                    await ReceiveAsync(standbys[back], source[back]);
                    PairSession.Say($"standby {back} is back");
                    Assert.True(await ProviderFailures.ConfirmAsync(session, token));
                }
                else
                {
                    await committing;
                }

                var stored = await session.FindReceiptAsync(ProviderWrites.Admission(write).OperationId, token) is not null;
                Assert.True(stored || !committing.IsCompletedSuccessfully, $"Seed {seed}, write {write}: told as done, and the store has no receipt of it.");
                if (stored)
                {
                    done.Add(write);
                }
            }
        }, create: true, bound: 4 * TestWait.Bound);

        await pair.First.KillAsync();
        var received = await Task.WhenAll(standbys.Select(standby => standby.AskAsync<decimal>("SELECT pg_last_wal_receive_lsn() - '0/0'::pg_lsn")));
        var chosen = standbys[received[0] >= received[1] ? 0 : 1];
        PairSession.Say($"the standbys received up to {received[0]} and {received[1]}; {done.Count} writes are done");
        Assert.True(await chosen.AskAsync<bool>("SELECT pg_promote(true, 60)"));
        var held = await chosen.AskAsync<string[]>($"SELECT array_agg(operation_id::text) FROM {Store}.receipts");
        Assert.Equal(done.Select(write => ProviderWrites.Admission(write).OperationId.ToString()).Order(StringComparer.Ordinal), held.Order(StringComparer.Ordinal));
    }

    // An empty source lets the standby end its connection. It is back once it receives again.
    private static async Task ReceiveAsync(PostgreSqlContainer standby, string source)
    {
        await standby.ExecuteAsync($"ALTER SYSTEM SET primary_conninfo = '{source}'");
        await standby.ReloadAsync();
        await Eventually.HoldsAsync(async _ => await standby.AskAsync<bool>("SELECT EXISTS (SELECT FROM pg_stat_wal_receiver WHERE status = 'streaming')") == (source != ""),
            "The standby did not leave or return.");
    }
}
