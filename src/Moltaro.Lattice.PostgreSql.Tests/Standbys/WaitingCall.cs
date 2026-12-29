using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys;

// A call of a session whose commit waits for the standby that is away, and what it is told.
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

    // However often the session is asked for its store, and however the wait of a question ends, it is in doubt, and tells of none
    // of the operations whether the store holds it: what stands on the first server alone could be gone after a failover.
    public static async Task ExpectNotLeadingAsync(StreamingPair pair, ILatticePersistenceSession session, LatticeOperationId[] operations,
        CancellationToken token)
    {
        await ExpectNoReceiptAsync(session, operations, token);
        foreach (var end in Enum.GetValues<EndOfWaitEnum>())
        {
            ExpectInDoubt($"leadership, whose wait ended {end},", await AskedAsync(pair, session, end, token));
            await ExpectNoReceiptAsync(session, operations, token);
        }
    }

    // The outcome is unknown: neither a success nor a refusal.
    public static void ExpectInDoubt(string call, Exception? told) =>
        Assert.True(told is LatticeException { Error: LatticeErrorEnum.IndeterminateOutcome },
            $"The {call} that the standby did not confirm was told as {told?.ToString() ?? "a success"}.");

    // What the session answers when it is asked for its store and the wait of that question ends so. Nobody else waits then, so
    // that the one whose wait is ended is this question. It is asked again only while the store cannot be had: the process of an
    // earlier connection still ends, or the driver still takes a server for lost.
    private static async Task<Exception?> AskedAsync(StreamingPair pair, ILatticePersistenceSession session, EndOfWaitEnum end, CancellationToken token)
    {
        while (true)
        {
            await pair.UntilNobodyWaitsAsync();
            var told = await EndedAsync(pair, end, limit => session.ConfirmLeadershipAsync(limit).AsTask(), token);
            if (told is not LatticeException { Error: LatticeErrorEnum.Unavailable })
            {
                return told;
            }

            await Task.Delay(10, token);
        }
    }

    private static async Task ExpectNoReceiptAsync(ILatticePersistenceSession session, LatticeOperationId[] operations, CancellationToken token)
    {
        foreach (var operation in operations)
        {
            var lookup = await Assert.ThrowsAsync<LatticeException>(() => session.FindReceiptAsync(operation, token).AsTask());
            Assert.Equal(LatticeErrorEnum.LeadershipLost, lookup.Error);
        }
    }
}
