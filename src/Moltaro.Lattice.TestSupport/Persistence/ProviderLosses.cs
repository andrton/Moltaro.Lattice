using System.Buffers;
using Xunit;
using static Moltaro.Lattice.TestSupport.Persistence.ProviderWrites;

namespace Moltaro.Lattice.TestSupport.Persistence;

// A session goes on only on a store that holds everything it saw confirmed, each commit and each transaction of the base
// (ILatticePersistenceSession): a checkpoint copies only what changed since what was confirmed, and forgets what it saved.
// And it goes on when only a reply or a connection was lost. The provider supplies how its store keeps a standby and fails
// over to it, how a reply is lost, and how a connection ends with a refusal.
internal static class ProviderLosses
{
    // The standby received everything but the last transaction: a commit, a save of the base or a move of its position.
    // Whether the session comes to it with a call of the base or takes its leadership back, it has lost it for good.
    // failOver leaves the session so that its next call of the base comes to the store.
    public static async Task LostTransactionAsync(ILatticePersistenceProvider provider, string lost,
        Func<Task> keep, Func<ILatticePersistenceSession, Task> failOver)
    {
        await InSessionAsync(provider, async (session, token) =>
        {
            await CommitAsync(session, token);
            await SaveAsync(session, 1, token);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
            await keep();
            await ChangeAsync(session, lost, token);
            await failOver(session);

            var save = await ErrorOfAsync(() => SaveAsync(session, 2, token));
            var move = await ErrorOfAsync(() => session.MoveBaseAsync(2, new byte[] { 3 }, token).AsTask());
            var leads = await ProviderFailures.ConfirmAsync(session, token);

            Assert.Equal((LatticeErrorEnum.LeadershipLost, LatticeErrorEnum.LeadershipLost, false), (save, move, leads));
        }, create: true);

        await InSessionAsync(provider, async (session, token) => await ExpectAsync(session, 1, 1, [[1]], token));
    }

    // The store holds the move or not. The session compares what it saw confirmed, which the store holds either way, so
    // it leads on, and the engine makes the checkpoint again. sendUnheard runs the move so that its reply is lost.
    public static async Task UnheardMoveAsync(ILatticePersistenceProvider provider, Func<Func<CancellationToken, Task>, Task> sendUnheard)
    {
        await InSessionAsync(provider, async (session, token) =>
        {
            await CommitAsync(session, token);
            await SaveAsync(session, 1, token);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
            await SaveAsync(session, 2, token);
            var unknown = await Assert.ThrowsAsync<LatticeException>(() =>
                sendUnheard(attempt => session.MoveBaseAsync(2, new byte[] { 2 }, attempt).AsTask()));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, unknown.Error);

            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            await SaveAsync(session, 2, token);
            await session.MoveBaseAsync(2, new byte[] { 3 }, token);
        }, create: true);

        await InSessionAsync(provider, async (session, token) => await ExpectAsync(session, 2, 3, [[1], [2]], token));
    }

    // The store refuses a commit, a save of the base or a move of its position, and its connection ends with the refusal:
    // nothing of it took effect. The session still leads, or its next call reports that the leadership is lost and it takes
    // it back; the same change succeeds then. refuse runs the change so that this happens to it.
    public static async Task RefusedChangeAsync(ILatticePersistenceProvider provider, string change, Func<Func<Task>, Task> refuse)
    {
        await InSessionAsync(provider, async (session, token) =>
        {
            await CommitAsync(session, token);
            await SaveAsync(session, 1, token);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
            Assert.Equal(LatticeErrorEnum.Unavailable, await ErrorOfAsync(() => refuse(() => ChangeAsync(session, change, token))));

            var next = await ErrorOfAsync(() => ChangeAsync(session, change, token));
            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
            if (next is not null)
            {
                Assert.Equal(LatticeErrorEnum.LeadershipLost, next);
                await ChangeAsync(session, change, token);
            }
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(change == "commit" ? 3UL : 2UL, session.HeadAtOpen.Sequence);
            var moved = change == "move" ? (byte)2 : (byte)1;
            await ExpectAsync(session, moved, moved, change == "save" ? [[1], [2]] : [[1]], token);
        });
    }

    // The error of a call, or null when it succeeded.
    private static async Task<LatticeErrorEnum?> ErrorOfAsync(Func<Task> call)
    {
        try
        {
            await call();
            return null;
        }
        catch (LatticeException error)
        {
            return error.Error;
        }
    }

    // Two writes, of the roots 1 and 2.
    private static async Task CommitAsync(ILatticePersistenceSession session, CancellationToken token) => Assert.Equal(2UL,
        await session.CommitAsync(0, 2, new byte[] { 1 }, new[] { Success(Admission(1)), Success(Admission(2)) }, ProgressReports.Ignored, token));

    // One more change after those of root 1: a third write, a save of root 2 or a move to it.
    private static Task ChangeAsync(ILatticePersistenceSession session, string change, CancellationToken token) => change switch
    {
        "commit" => session.CommitAsync(2, 3, new byte[] { 1 }, new[] { Success(Admission(3)) }, ProgressReports.Ignored, token).AsTask(),
        "save" => SaveAsync(session, 2, token),
        "move" => session.MoveBaseAsync(2, new byte[] { 2 }, token).AsTask(),
        _ => throw new ArgumentOutOfRangeException(nameof(change)),
    };

    private static Task SaveAsync(ILatticePersistenceSession session, byte id, CancellationToken token) => session.SaveBaseAsync(default,
        new[] { new LatticeSavedRoot(1, new[] { id }, id, new ReadOnlySequence<byte>([id])) }, ProgressReports.Ignored, token).AsTask();

    private static async Task ExpectAsync(ILatticePersistenceSession session, ulong position, byte state, byte[][] images, CancellationToken token)
    {
        Assert.Equal(position, session.HeadAtOpen.BaseSequence);
        Assert.Equal([state], session.HeadAtOpen.BaseState.ToArray());
        Assert.Equal(images, (await ProviderBase.ReadAsync(session, token)).OrderBy(image => image[0]));
    }
}
