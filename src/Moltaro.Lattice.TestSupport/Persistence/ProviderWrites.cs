using System.Buffers;
using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// Each scenario starts with a fresh store. The provider treats all engine bytes as opaque.
internal static class ProviderWrites
{
    public static async Task AdmissionAsync(ILatticePersistenceProvider provider)
    {
        var original = Admission(1);
        var fresh = Admission(2);
        byte[] state = [1, 0, 255];
        var fingerprint = original.Fingerprint.ToArray();
        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 0, 0, []);
            Assert.Null(await session.FindReceiptAsync(original.OperationId, token));
            var candidate = original with { Fingerprint = fingerprint };
            Assert.True(await session.AdmitAsync(state, new[] { candidate }, token));
            Array.Clear(fingerprint);
            Array.Clear(state);
            AssertHead(session, 0, 0, []);

            var duplicate = original with { Fingerprint = fresh.Fingerprint, ExpiresAt = original.ExpiresAt.AddDays(1) };
            Assert.False(await session.AdmitAsync(new byte[] { 7 }, new[] { fresh, duplicate }, token));
            Assert.False(await session.AdmitAsync(new byte[] { 8 }, new[] { fresh, fresh }, token));
            Assert.Null(await session.FindReceiptAsync(fresh.OperationId, token));
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 0, 0, [1, 0, 255]);
            Assert.Null(await session.FindReceiptAsync(fresh.OperationId, token));
            AssertReceipt(await session.FindReceiptAsync(original.OperationId, token), original,
                LatticeOperationStateEnum.Pending, null, []);
            Assert.True(await session.AdmitAsync(new byte[] { 9 }, default, token));
            AssertHead(session, 0, 0, [1, 0, 255]);
        });

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 0, 0, [9]);
            AssertReceipt(await session.FindReceiptAsync(original.OperationId, token), original,
                LatticeOperationStateEnum.Pending, null, []);
        });
    }

    public static async Task FingerprintAsync(ILatticePersistenceProvider provider, int length)
    {
        var original = Admission(1);
        var invalid = Admission(2) with { Fingerprint = new byte[length] };
        await InSessionAsync(provider, async (session, token) =>
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                session.AdmitAsync(new byte[] { 1 }, new[] { original, invalid }, token).AsTask());
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 0, 0, []);
            Assert.Null(await session.FindReceiptAsync(original.OperationId, token));
            Assert.Null(await session.FindReceiptAsync(invalid.OperationId, token));
        });
    }

    public static async Task CommitAsync(ILatticePersistenceProvider provider)
    {
        var batch = Admission(1);
        var rejected = Admission(2);
        var noChange = Admission(3);
        var another = Admission(4);
        LatticePersistenceReceipt? pending = null;
        LatticePersistenceReceipt? committed = null;
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await session.AdmitAsync(new byte[] { 7 }, new[] { batch, rejected, noChange, another }, token));
            pending = await session.FindReceiptAsync(batch.OperationId, token);
            byte[] outcome = [3, 0, 255];
            byte[] first = [1, 2];
            byte[] last = [3, 4, 5];
            LatticePersistenceDecision[] group =
            [
                new(batch.OperationId, outcome, JournalSegment.Pair(first, last)),
                new(rejected.OperationId, new byte[] { 6 }, null),
                new(noChange.OperationId, new byte[] { 7 }, ReadOnlySequence<byte>.Empty),
            ];
            Assert.Equal(2ul, await session.CommitAsync(0, 2, group, token));
            Array.Clear(first);
            Array.Clear(last);
            Array.Clear(outcome);
            committed = await session.FindReceiptAsync(batch.OperationId, token);
            var refusal = new LatticePersistenceDecision(another.OperationId, new byte[] { 8 }, null);
            Assert.Equal(2ul, await session.CommitAsync(2, 2, new[] { refusal }, token));
            AssertHead(session, 0, 0, []);
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 2, 2, [7]);
            AssertReceipt(await session.FindReceiptAsync(batch.OperationId, token), batch,
                LatticeOperationStateEnum.Committed, 1, [3, 0, 255]);
            AssertReceipt(await session.FindReceiptAsync(noChange.OperationId, token), noChange,
                LatticeOperationStateEnum.Committed, 2, [7]);
            AssertReceipt(await session.FindReceiptAsync(rejected.OperationId, token), rejected,
                LatticeOperationStateEnum.Rejected, null, [6]);
            AssertReceipt(await session.FindReceiptAsync(another.OperationId, token), another,
                LatticeOperationStateEnum.Rejected, null, [8]);

            await CheckIntervalAsync(0, 2);
            await CheckIntervalAsync(0, 1);
            await CheckIntervalAsync(1, 2);
            await CheckIntervalAsync(2, 2);

            async Task CheckIntervalAsync(ulong after, ulong through)
            {
                var sequence = after;
                await foreach (var entry in session.ReadJournalAsync(after, through, token))
                {
                    Assert.Equal(++sequence, entry.Sequence);
                    Assert.Equal(sequence == 1 ? batch.OperationId : noChange.OperationId, entry.OperationId);
                    byte[] expected = sequence == 1 ? [1, 2, 3, 4, 5] : [];
                    Assert.Equal(expected, entry.Effects.ToArray());
                }

                Assert.Equal(through, sequence);
            }
        });

        // Even after both sessions have closed, each lookup owns the bytes it returned.
        AssertReceipt(pending, batch, LatticeOperationStateEnum.Pending, null, []);
        AssertReceipt(committed, batch, LatticeOperationStateEnum.Committed, 1, [3, 0, 255]);
    }

    public static async Task RollbackAsync(ILatticePersistenceProvider provider)
    {
        var done = Admission(1);
        var waiting = Admission(2);
        var missing = Admission(3);
        var success = Success(waiting);
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await session.AdmitAsync(new byte[] { 9 }, new[] { done, waiting }, token));
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                session.CommitAsync(0, 0, default, token).AsTask());
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                session.CommitAsync(0, 1, new[] { success, success }, token).AsTask());
            Assert.Equal(1ul, await session.CommitAsync(0, 3, new[] { Success(done) }, token));
        }, create: true);

        await RefusedAsync(0, 4, success);
        await RefusedAsync(2, 4, success);
        await RefusedAsync(1, 2, success);
        await RefusedAsync(1, 4, new LatticePersistenceDecision(waiting.OperationId, new byte[] { 1 }, null));
        await RefusedAsync(1, 4, success, Success(missing));
        await RefusedAsync(1, 4, success, Success(done));

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 1, 3, [9]);
            AssertReceipt(await session.FindReceiptAsync(done.OperationId, token), done,
                LatticeOperationStateEnum.Committed, 1, [1]);
            AssertReceipt(await session.FindReceiptAsync(waiting.OperationId, token), waiting,
                LatticeOperationStateEnum.Pending, null, []);
            Assert.Null(await session.FindReceiptAsync(missing.OperationId, token));
            Assert.Equal(2ul, await session.CommitAsync(1, 4, new[] { success }, token));
        });

        Task RefusedAsync(ulong sequence, long root, params LatticePersistenceDecision[] group) =>
            InSessionAsync(provider, async (session, token) =>
            {
                var error = await Assert.ThrowsAsync<LatticeException>(() =>
                    session.CommitAsync(sequence, root, group, token).AsTask());
                Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
            });
    }

    public static async Task CancelledAsync(ILatticePersistenceProvider provider)
    {
        var admitted = Admission(1);
        var absent = Admission(2);
        var cancelled = new CancellationToken(canceled: true);
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.True(await session.AdmitAsync(new byte[] { 1 }, new[] { admitted }, token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.AdmitAsync(new byte[] { 2 }, new[] { absent }, cancelled).AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.CommitAsync(0, 1, new[] { Success(admitted) }, cancelled).AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.FindReceiptAsync(admitted.OperationId, cancelled).AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await using var entries = session.ReadJournalAsync(0, 1, cancelled).GetAsyncEnumerator();
                await entries.MoveNextAsync();
            });
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 0, 0, [1]);
            AssertReceipt(await session.FindReceiptAsync(admitted.OperationId, token), admitted,
                LatticeOperationStateEnum.Pending, null, []);
            Assert.Null(await session.FindReceiptAsync(absent.OperationId, token));
        });
    }

    public static LatticePersistenceAdmission Admission(byte suffix)
    {
        var id = LatticeOperationId.Parse($"ffffffffffffffff-0000000000000001-{suffix:x32}");
        var admitted = DateTimeOffset.UnixEpoch.AddTicks(1);
        var fingerprint = Enumerable.Repeat(suffix, 32).ToArray();
        return new LatticePersistenceAdmission(id, fingerprint, admitted, admitted.AddTicks(1));
    }

    public static LatticePersistenceDecision Success(LatticePersistenceAdmission admission) =>
        new(admission.OperationId, new byte[] { 1 }, new ReadOnlySequence<byte>(new byte[] { 2 }));

    public static async Task InSessionAsync(
        ILatticePersistenceProvider provider,
        Func<ILatticePersistenceSession, CancellationToken, Task> action,
        bool create = false)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        ReadOnlyMemory<byte>? catalog = create ? new ReadOnlyMemory<byte>(new byte[] { 1 }) : null;
        var session = await provider.OpenAsync(catalog, limit.Token);
        try
        {
            await action(session, limit.Token);
        }
        finally
        {
            await session.CloseAsync(limit.Token);
        }
    }

    private static void AssertHead(ILatticePersistenceSession session, ulong sequence, long lastRoot, byte[] state)
    {
        Assert.Equal(sequence, session.HeadAtOpen.Sequence);
        Assert.Equal(lastRoot, session.HeadAtOpen.LastRootId);
        Assert.Equal(state, session.HeadAtOpen.AdmissionState.ToArray());
    }

    private static void AssertReceipt(
        LatticePersistenceReceipt? snapshot, LatticePersistenceAdmission expected,
        LatticeOperationStateEnum state, ulong? sequence, byte[] outcome)
    {
        Assert.True(snapshot.HasValue);
        var receipt = snapshot.Value;
        Assert.Equal(expected.OperationId, receipt.Admission.OperationId);
        Assert.Equal(expected.Fingerprint.ToArray(), receipt.Admission.Fingerprint.ToArray());
        Assert.Equal(expected.AdmittedAt, receipt.Admission.AdmittedAt);
        Assert.Equal(expected.ExpiresAt, receipt.Admission.ExpiresAt);
        Assert.Equal(state, receipt.State);
        Assert.Equal(sequence, receipt.Sequence);
        Assert.Equal(outcome, receipt.Outcome.ToArray());
    }
}
