using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// What the probes do with a session of a pair whose connections go through a proxy.
internal static class PairSession
{
    // The answers of the server to a session that takes its store back over a new connection: the login, the settings, the lock,
    // the counters and the commit that changes nothing.
    public const int Steps = 5;

    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(10);

    // Write n of the store, after n - 1 others.
    public static Task CommitAsync(ILatticePersistenceSession session, byte write, CancellationToken token) =>
        CommitAsync(session, write - 1UL, write, token);

    public static async Task CommitAsync(ILatticePersistenceSession session, ulong expected, byte write, CancellationToken token) =>
        Assert.Equal(expected + 1, await session.CommitAsync(expected, (long)expected + 1, new[] { write },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

    // Until the first server has ended every process of the session, whose connections have that application name.
    public static Task UntilGoneAsync(StreamingPair pair, string application) => Eventually.HoldsAsync(
        async _ => await pair.First.AskAsync<long>($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{application}'") == 0,
        "The first server did not end the earlier connection of the session.");

    // Asks the session for its store, and returns once the answer of the number given stands on the way back, or once the last
    // step waits for the standby. The question itself goes on. One that ended before that step had no store to take back and is
    // asked again: the driver takes the first server for lost for a while, and then finds only the standby.
    public static async Task<Task<bool>> AskUntilAsync(StreamingPair pair, NetworkProxy proxy, ILatticePersistenceSession session, int answer,
        bool waits, CancellationToken token)
    {
        while (true)
        {
            if (!waits)
            {
                proxy.HoldEndOfAnswer(answer);
            }

            var asked = session.ConfirmLeadershipAsync(token).AsTask();
            if (waits)
            {
                await pair.UntilWaitingAsync(asked);
            }
            else
            {
                await Eventually.HoldsAsync(() => proxy.HeldReplies == 1 || asked.IsCompleted, $"The server did not give the answer {answer}.");
            }

            if (!asked.IsCompleted)
            {
                Say($"the question stands at step {answer}");
                return asked;
            }

            var told = await Record.ExceptionAsync(() => asked);
            Say($"a question ended before step {answer}: {told?.Message}");
            Assert.True(told is LatticeException { Error: LatticeErrorEnum.Unavailable },
                $"The question ended before its step {answer}: {told?.ToString() ?? "it was answered"}");
            await Task.Delay(10, token);
        }
    }

    // The question whose server ended is no leadership, unless it may lead for a reason that the probe names. Its server can be
    // gone without a word, and a session leaves it to its caller how long it waits: the question gets the deadline of an attempt
    // here, as the engine gives one. It ends as cancelled only while the commit that takes the store back was not sent.
    public static async Task ExpectNoLeadershipAsync(Task<bool> asked, CancellationTokenSource attempt, bool sent, bool unless)
    {
        attempt.CancelAfter(Attempt);
        var leads = false;
        var told = await Record.ExceptionAsync(async () => leads = await asked.WaitAsync(TestWait.Bound));
        Say($"the question ended with {told?.GetType().Name ?? $"an answer, leads: {leads}"}, its deadline had {(attempt.IsCancellationRequested ? "" : "not ")}passed");
        Assert.True((unless && leads)
            || told is LatticeException { Error: LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome }
            || (told is OperationCanceledException && !sent && attempt.IsCancellationRequested),
            $"The session whose server ended was told {told?.ToString() ?? $"that it leads: {leads}"}.");
    }

    // What the probe does and when, for the one who reads a failure.
    public static void Say(string what) => TestContext.Current.TestOutputHelper?.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {what}");
}
