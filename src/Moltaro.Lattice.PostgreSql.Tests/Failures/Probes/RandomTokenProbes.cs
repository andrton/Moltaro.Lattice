using System.Buffers;
using System.Diagnostics;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// The token of any call of a session fires at any moment of it, without a synchronous standby. Every other cancel request of the
// driver is late: the proxy holds it until the driver has given up waiting for it, and lets it through during the write behind
// the call. The call tells the truth, the calls after it, whose tokens do not fire, are neither refused nor in doubt for it, and
// no connection stays behind.
public sealed class RandomTokenProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const int Steps = 40;

    private enum CallEnum
    {
        Commit,
        LargeCommit,
        Save,
        Move,
        Journal,
        Lookup,
        Leadership,
    }

    [PostgreSqlTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_token_that_fires_at_any_moment_of_a_call_changes_the_outcome_of_no_other_and_leaves_nothing_behind(int seed)
    {
        var store = $"tokens_{seed}";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
        {
            ApplicationName = store,
            Timeout = 1,
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        var steps = new List<string>();
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(connection.ConnectionString, store), async (session, token) =>
        {
            var random = new Random(seed);
            var committed = 0UL;
            byte write = 0;
            for (var step = 0; step < Steps; step++)
            {
                var call = (CallEnum)random.Next(Enum.GetValues<CallEnum>().Length);
                var bytes = call == CallEnum.LargeCommit ? Transfer.LargeGroupBytes * 5 / 2 : 10;
                var after = TimeSpan.FromMicroseconds(random.Next(call == CallEnum.LargeCommit ? 60_000 : 6_000));
                write++;
                var late = step % 2 == 0;
                if (late)
                {
                    proxy.HoldNext();
                }

                var told = await FiredAsync(limit => CallAsync(session, call, committed, write, bytes, limit), after, token);
                var held = proxy.HeldBytes;
                steps.Add($"{call} {write} after {after.TotalMilliseconds} ms: {Told(told)}{(held > 0 ? $", {held} bytes held" : "")}");
                if (held == 0)
                {
                    await proxy.ReleaseAsync();
                }

                if (told is LatticeException { Error: LatticeErrorEnum.LeadershipLost })
                {
                    Fail("told that it does not lead, although it had just led");
                }

                // The next call finds the leadership or takes it back, and tells no doubt.
                await LeadAsync(session, token);
                if (call is CallEnum.Commit or CallEnum.LargeCommit)
                {
                    var stored = await session.FindReceiptAsync(ProviderWrites.Admission(write).OperationId, token) is not null;
                    if ((told is null && !stored) || (stored && told is OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable }))
                    {
                        Fail($"the write {write} is {(stored ? "" : "not ")}stored");
                    }

                    committed += stored ? 1UL : 0UL;
                }

                write++;
                var behind = CommitAsync(session, committed, write, Transfer.LargeGroupBytes * 5 / 2, token);
                await Task.Delay(random.Next(30), token);
                await proxy.ReleaseAsync();
                var next = await Record.ExceptionAsync(() => behind);
                if (next is not null)
                {
                    Fail($"the write behind it failed: {next}");
                }

                committed++;
                next = await Record.ExceptionAsync(() => session.SaveBaseAsync(default, default, ProgressReports.Ignored, token).AsTask());
                if (next is not null)
                {
                    Fail($"the save behind it failed: {next}");
                }
            }

            Assert.Equal((long)committed, await database.AskAsync<long>($"SELECT count(*) FROM {store}.receipts"));
            await ExpectSessionsAsync(store, 2);
            TestContext.Current.TestOutputHelper?.WriteLine(string.Join("\n", steps));
        }, create: true, bound: 2 * TestWait.Bound);
        await ExpectSessionsAsync(store, 0);

        void Fail(string what) => Assert.Fail($"Seed {seed}: {what}. {string.Join("\n", steps)}");
    }

    // The driver sends its cancel request on the thread that fires the token.
    private static async Task<Exception?> FiredAsync(Func<CancellationToken, Task> call, TimeSpan after, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var begun = new ManualResetEventSlim();
        var firing = OwnThread.Run(() =>
        {
            begun.Wait(token);
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < after)
            {
                Thread.SpinWait(20);
            }

            attempt.Cancel();
        });
        begun.Set();
        var told = await Record.ExceptionAsync(() => call(attempt.Token));
        await firing;
        return told;
    }

    private static Task CallAsync(ILatticePersistenceSession session, CallEnum call, ulong committed, byte write, int bytes, CancellationToken token) => call switch
    {
        CallEnum.Commit or CallEnum.LargeCommit => CommitAsync(session, committed, write, bytes, token),
        CallEnum.Save => session.SaveBaseAsync(default, new[] { new LatticeSavedRoot(1, new[] { write }, write, new(new byte[bytes])) },
            ProgressReports.Ignored, token).AsTask(),
        CallEnum.Move => session.MoveBaseAsync(committed, new[] { write }, token).AsTask(),
        CallEnum.Journal => ReadAsync(session, committed, token),
        CallEnum.Lookup => session.FindReceiptAsync(ProviderWrites.Admission(write).OperationId, token).AsTask(),
        _ => session.ConfirmLeadershipAsync(token).AsTask(),
    };

    private static Task CommitAsync(ILatticePersistenceSession session, ulong committed, byte write, int bytes, CancellationToken token) =>
        session.CommitAsync(committed, (long)committed + 1, new[] { write },
            new[] { new LatticePersistenceDecision(ProviderWrites.Admission(write), new byte[] { 1 }, new ReadOnlySequence<byte>(new byte[bytes])) },
            ProgressReports.Ignored, token).AsTask();

    // The last entries, which no move has removed.
    private static async Task ReadAsync(ILatticePersistenceSession session, ulong committed, CancellationToken token)
    {
        await foreach (var entry in session.ReadJournalAsync(committed - Math.Min(committed, 3), committed, token))
        {
            Assert.True(entry.Sequence <= committed);
        }
    }

    private static async Task LeadAsync(ILatticePersistenceSession session, CancellationToken token) =>
        Assert.True(await ProviderFailures.ConfirmAsync(session, token));

    // In this database: the view shows the whole server, where another run of this class can be under way.
    private Task ExpectSessionsAsync(string store, int most) => Eventually.HoldsAsync(
        async _ => await database.AskAsync<long>(
            $"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{store}' AND datname = current_database()") <= most,
        $"More than {most} connections of the session are left.");

    private static string Told(Exception? told) => (told as LatticeException)?.Error.ToString() ?? told?.GetType().Name ?? "success";
}
