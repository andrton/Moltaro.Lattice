using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;
using static Moltaro.Lattice.TestSupport.Persistence.ProviderWrites;

namespace Moltaro.Lattice.TestSupport.Persistence;

// The three kinds of failure of a call that changes the store (ILatticePersistenceSession), each produced on a
// fresh store: a definite rejection, an unknown outcome and the loss of leadership, and the confirmation that
// takes the leadership back only while the leadership number is the session's own. The provider supplies how
// its leadership session is ended from outside while the master lives, and waits until it has ended.
internal static class ProviderFailures
{
    public static async Task KindsAsync(ILatticePersistenceProvider provider, Func<Task> endSession)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        var first = Success(Admission(1));
        var second = Success(Admission(2));
        var third = Success(Admission(3));
        var session = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, token);
        try
        {
            // A definite rejection: the store rolled the transaction back, and the session still leads.
            var rejected = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(5, 1, new byte[] { 1 }, new[] { first }, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, rejected.Error);
            Assert.Null(await session.FindReceiptAsync(first.Admission.OperationId, token));
            Assert.Equal(1ul, await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { first }, ProgressReports.Ignored, token));
            Assert.True(await session.ConfirmLeadershipAsync(token));

            // An unknown outcome: the session ended under a commit.
            await endSession();
            var unknown = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(1, 2, new byte[] { 2 }, new[] { second }, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, unknown.Error);

            // The loss of leadership: the session knows that its connection ended and sends nothing.
            var lost = await Assert.ThrowsAsync<LatticeException>(() =>
                session.CommitAsync(1, 2, new byte[] { 2 }, new[] { second }, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.LeadershipLost, lost.Error);

            // The number is still the session's own: it takes the leadership back, and the unknown outcome
            // is settled by the operation ID.
            Assert.True(await ConfirmAsync(session, token));
            Assert.Null(await session.FindReceiptAsync(second.Admission.OperationId, token));
            Assert.Equal(2ul, await session.CommitAsync(1, 2, new byte[] { 2 }, new[] { second }, ProgressReports.Ignored, token));

            // Another master takes the store and gives it up: the number is no longer the session's.
            await endSession();
            await TakeAndReleaseAsync(provider, token);
            Assert.False(await ConfirmAsync(session, token));
            foreach (var change in new Func<Task>[]
            {
                () => session.CommitAsync(2, 3, new byte[] { 3 }, new[] { third }, ProgressReports.Ignored, token).AsTask(),
                () => session.SaveBaseAsync(new long[] { 1 }, ReadOnlyMemory<LatticeSavedRoot>.Empty, ProgressReports.Ignored, token).AsTask(),
                () => session.MoveBaseAsync(1, new byte[] { 1 }, token).AsTask(),
            })
            {
                Assert.Equal(LatticeErrorEnum.LeadershipLost, (await Assert.ThrowsAsync<LatticeException>(change)).Error);
            }
        }
        finally
        {
            await session.CloseAsync(token);
        }

        await InSessionAsync(provider, async (next, nextToken) =>
        {
            Assert.Equal(2ul, next.HeadAtOpen.Sequence);
            Assert.Equal(0ul, next.HeadAtOpen.BaseSequence);
            Assert.NotNull(await next.FindReceiptAsync(second.Admission.OperationId, nextToken));
            Assert.Null(await next.FindReceiptAsync(third.Admission.OperationId, nextToken));
        });
    }

    // Tries again while the store reports that the leadership is still held elsewhere.
    public static async Task<bool> ConfirmAsync(ILatticePersistenceSession session, CancellationToken token)
    {
        while (true)
        {
            try
            {
                return await session.ConfirmLeadershipAsync(token);
            }
            catch (LatticeException error) when (error.Error == LatticeErrorEnum.Unavailable)
            {
                await Task.Delay(10, token);
            }
        }
    }

    // Another master takes the store and gives it up, once the leadership the session held has ended.
    public static async Task TakeAndReleaseAsync(ILatticePersistenceProvider provider, CancellationToken token)
    {
        while (true)
        {
            try
            {
                var other = await provider.OpenAsync(null, AnyCatalog.Accepted, 0, token);
                await other.CloseAsync(token);
                return;
            }
            catch (LatticeException error) when (error.Error == LatticeErrorEnum.Unavailable)
            {
                await Task.Delay(10, token);
            }
        }
    }
}
