using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Away;

// A call of a session whose commit waits for the standby that is away.
internal static class WaitingCall
{
    // While the standby is there: what the store needs before the change (StoreChange), so that the change alone waits. The
    // connection of the base, which the first save opens, begins with a transaction of its own.
    public static async Task PrepareAsync(ILatticePersistenceSession session, string change, CancellationToken token)
    {
        await StoreChange.PrepareAsync(session, change, token);
        if (change is "save" or "move")
        {
            await session.SaveBaseAsync(default, default, ProgressReports.Ignored, token);
        }
    }

    // What the call reported once its wait was ended so, null for a success. A call that ended without a wait reports the same.
    public static async Task<Exception?> EndedAsync(StreamingPair pair, EndOfWaitEnum end, Func<CancellationToken, Task> call,
        CancellationToken cancellationToken)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var called = call(attempt.Token);
        await pair.UntilWaitingAsync(called);
        await (end switch
        {
            EndOfWaitEnum.ByItsToken => attempt.CancelAsync(),
            EndOfWaitEnum.ByAnAdministrator => pair.CancelWaitingAsync(),
            _ => pair.EndWaitingAsync(),
        });
        return await Record.ExceptionAsync(() => called.WaitAsync(TestWait.Bound, CancellationToken.None));
    }

    // The outcome is unknown: neither a success nor a refusal.
    public static void ExpectInDoubt(string call, Exception? told) =>
        Assert.True(told is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome },
            $"The {call} that the standby did not confirm was told as {told?.ToString() ?? "a success"}.");
}
