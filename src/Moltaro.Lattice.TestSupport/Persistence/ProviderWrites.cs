using System.Buffers;
using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// Each scenario starts with a fresh store. The provider treats all engine bytes as opaque.
// A failed commit may end its session, so every refusal is checked in a session of its own.
internal static class ProviderWrites
{
    public static async Task StateAsync(ILatticePersistenceProvider provider)
    {
        var original = Admission(1);
        var fresh = Admission(2);
        byte[] state = [1, 0, 255];
        var fingerprint = original.Fingerprint.ToArray();
        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 0, 0, []);
            Assert.Null(await session.FindReceiptAsync(original.OperationId, token));
            Assert.Equal(0ul, await session.CommitAsync(0, 0, state, default, ProgressReports.Ignored, token));
            Array.Clear(state);
            var candidate = Success(original with { Fingerprint = fingerprint });
            Assert.Equal(1ul, await session.CommitAsync(0, 1, new byte[] { 2 }, new[] { candidate }, ProgressReports.Ignored, token));
            Array.Clear(fingerprint);
            AssertHead(session, 0, 0, []);
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 1, 1, [2]);
            AssertReceipt(await session.FindReceiptAsync(original.OperationId, token), original,
                LatticeOperationStateEnum.Committed, 1, [1]);
            var duplicate = original with { Fingerprint = fresh.Fingerprint, ExpiresAt = original.ExpiresAt.AddDays(1) };
            var error = await Assert.ThrowsAsync<LatticeException>(() => session.CommitAsync(
                1, 2, new byte[] { 7 }, new[] { Success(fresh), Success(duplicate) }, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        });

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 1, 1, [2]);
            Assert.Null(await session.FindReceiptAsync(fresh.OperationId, token));
            AssertReceipt(await session.FindReceiptAsync(original.OperationId, token), original,
                LatticeOperationStateEnum.Committed, 1, [1]);
            Assert.Equal(1ul, await session.CommitAsync(1, 1, new byte[] { 9 }, default, ProgressReports.Ignored, token));
        });

        await InSessionAsync(provider, (session, _) =>
        {
            AssertHead(session, 1, 1, [9]);
            return Task.CompletedTask;
        });
    }

    public static async Task FingerprintAsync(ILatticePersistenceProvider provider, int length)
    {
        var original = Admission(1);
        var invalid = Admission(2) with { Fingerprint = new byte[length] };
        await InSessionAsync(provider, async (session, token) =>
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => session.CommitAsync(
                0, 2, new byte[] { 1 }, new[] { Success(original), Success(invalid) }, ProgressReports.Ignored, token).AsTask());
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
        LatticePersistenceReceipt? committed = null;
        await InSessionAsync(provider, async (session, token) =>
        {
            byte[] outcome = [3, 0, 255];
            byte[] first = [1, 2];
            byte[] last = [3, 4, 5];
            LatticePersistenceDecision[] group =
            [
                new(batch, outcome, JournalSegment.Pair(first, last)),
                new(rejected, new byte[] { 6 }, null),
                new(noChange, new byte[] { 7 }, ReadOnlySequence<byte>.Empty),
            ];
            Assert.Equal(2ul, await session.CommitAsync(0, 2, new byte[] { 7 }, group, ProgressReports.Ignored, token));
            Array.Clear(first);
            Array.Clear(last);
            Array.Clear(outcome);
            committed = await session.FindReceiptAsync(batch.OperationId, token);
            var refusal = new LatticePersistenceDecision(another, new byte[] { 8 }, null);
            Assert.Equal(2ul, await session.CommitAsync(2, 2, new byte[] { 8 }, new[] { refusal }, ProgressReports.Ignored, token));
            AssertHead(session, 0, 0, []);
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 2, 2, [8]);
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

        // Even after both sessions have closed, a lookup owns the bytes it returned.
        AssertReceipt(committed, batch, LatticeOperationStateEnum.Committed, 1, [3, 0, 255]);
    }

    public static async Task RollbackAsync(ILatticePersistenceProvider provider)
    {
        var done = Admission(1);
        var waiting = Admission(2);
        var success = Success(waiting);
        await InSessionAsync(provider, async (session, token) =>
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                session.CommitAsync(0, 1, new byte[] { 5 }, new[] { success, success }, ProgressReports.Ignored, token).AsTask());
            await Assert.ThrowsAnyAsync<ArgumentException>(() => session.CommitAsync(
                0, 1, new byte[] { 5 }, new[] { success, success with { Effects = null } }, ProgressReports.Ignored, token).AsTask());
            Assert.Equal(1ul, await session.CommitAsync(0, 3, new byte[] { 9 }, new[] { Success(done) }, ProgressReports.Ignored, token));
        }, create: true);

        await RefusedAsync(0, 4, success);
        await RefusedAsync(2, 4, success);
        await RefusedAsync(1, 2, success);
        await RefusedAsync(1, 4, new LatticePersistenceDecision(waiting, new byte[] { 1 }, null));
        await RefusedAsync(1, 4, success, Success(done));
        await RefusedAsync(0, 3);
        await RefusedAsync(1, 4);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 1, 3, [9]);
            AssertReceipt(await session.FindReceiptAsync(done.OperationId, token), done,
                LatticeOperationStateEnum.Committed, 1, [1]);
            Assert.Null(await session.FindReceiptAsync(waiting.OperationId, token));
            Assert.Equal(2ul, await session.CommitAsync(1, 4, new byte[] { 10 }, new[] { success }, ProgressReports.Ignored, token));
        });

        Task RefusedAsync(ulong sequence, long root, params LatticePersistenceDecision[] group) =>
            InSessionAsync(provider, async (session, token) =>
            {
                var error = await Assert.ThrowsAsync<LatticeException>(() =>
                    session.CommitAsync(sequence, root, new byte[] { 5 }, group, ProgressReports.Ignored, token).AsTask());
                Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
            });
    }

    public static async Task CancelledAsync(ILatticePersistenceProvider provider)
    {
        var committed = Admission(1);
        var absent = Admission(2);
        var cancelled = new CancellationToken(canceled: true);
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(1ul, await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { Success(committed) }, ProgressReports.Ignored, token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CommitAsync(
                1, 2, new byte[] { 2 }, new[] { Success(absent) }, ProgressReports.Ignored, cancelled).AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.CommitAsync(1, 1, new byte[] { 3 }, default, ProgressReports.Ignored, cancelled).AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.FindReceiptAsync(committed.OperationId, cancelled).AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await using var entries = session.ReadJournalAsync(0, 1, cancelled).GetAsyncEnumerator();
                await entries.MoveNextAsync();
            });
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 1, 1, [1]);
            AssertReceipt(await session.FindReceiptAsync(committed.OperationId, token), committed,
                LatticeOperationStateEnum.Committed, 1, [1]);
            Assert.Null(await session.FindReceiptAsync(absent.OperationId, token));
        });
    }

    // A read of the journal held open between two entries while the same session commits the next one.
    public static async Task CommitDuringReadAsync(ILatticePersistenceProvider provider)
    {
        await InSessionAsync(provider, async (session, token) =>
        {
            LatticePersistenceDecision[] group = [Entry(1), Entry(2), Entry(3)];
            Assert.Equal(3ul, await session.CommitAsync(0, 3, new byte[] { 1 }, group, ProgressReports.Ignored, token));

            var sequence = 0ul;
            await using (var entries = session.ReadJournalAsync(0, 3, token).GetAsyncEnumerator(token))
            {
                Assert.True(await entries.MoveNextAsync());
                ExpectEntry(entries.Current, ++sequence);
                Assert.Equal(4ul, await session.CommitAsync(3, 4, new byte[] { 2 }, new[] { Entry(4) }, ProgressReports.Ignored, token));
                while (await entries.MoveNextAsync())
                {
                    ExpectEntry(entries.Current, ++sequence);
                }
            }

            Assert.Equal(3ul, sequence);
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            AssertHead(session, 4, 4, [2]);
            var sequence = 3ul;
            await foreach (var entry in session.ReadJournalAsync(3, 4, token))
            {
                ExpectEntry(entry, ++sequence);
            }

            Assert.Equal(4ul, sequence);
        });

        // Entry n carries n bytes of value n, so that a gap or a repeat shows.
        static LatticePersistenceDecision Entry(byte n) =>
            new(Admission(n), new byte[] { n }, new ReadOnlySequence<byte>(Enumerable.Repeat(n, n).ToArray()));

        static void ExpectEntry(LatticeJournalEntry entry, ulong sequence)
        {
            Assert.Equal(sequence, entry.Sequence);
            Assert.Equal(Admission((byte)sequence).OperationId, entry.OperationId);
            Assert.Equal(Enumerable.Repeat((byte)sequence, (int)sequence).ToArray(), entry.Effects.ToArray());
        }
    }

    public static LatticePersistenceAdmission Admission(byte suffix)
    {
        var id = LatticeOperationId.Parse($"ffffffffffffffff-0000000000000001-{suffix:x32}");
        var admitted = DateTimeOffset.UnixEpoch.AddTicks(1);
        var fingerprint = Enumerable.Repeat(suffix, 32).ToArray();
        return new LatticePersistenceAdmission(id, fingerprint, admitted, admitted.AddTicks(1));
    }

    public static LatticePersistenceDecision Success(LatticePersistenceAdmission admission) =>
        new(admission, new byte[] { 1 }, new ReadOnlySequence<byte>(new byte[] { 2 }));

    // The action has the bound of these tests, unless a test that itself waits for much gives it a longer one.
    public static async Task InSessionAsync(
        ILatticePersistenceProvider provider,
        Func<ILatticePersistenceSession, CancellationToken, Task> action,
        bool create = false,
        uint nonce = 0,
        TimeSpan? bound = null)
    {
        using var limit = new CancellationTokenSource(bound ?? TestWait.Bound);
        ReadOnlyMemory<byte>? catalog = create ? new ReadOnlyMemory<byte>(new byte[] { 1 }) : null;
        var session = await provider.OpenAsync(catalog, AnyCatalog.Accepted, nonce, limit.Token);
        try
        {
            await action(session, limit.Token);
        }
        catch
        {
            // What the action failed of is told, also when the close fails after it.
            await CloseAsync(session).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        await CloseAsync(session);
    }

    // With a time of its own, since that of the action can be up, and on a thread of its own: after a failure a driver can hold
    // the one that ends its connection, and the test would tell nothing.
    private static async Task CloseAsync(ILatticePersistenceSession session)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var closing = OwnThread.Run(() => session.CloseAsync(limit.Token));
        await Eventually.EndsAsync(closing);
        await closing;
    }

    private static void AssertHead(ILatticePersistenceSession session, ulong sequence, long lastRoot, byte[] state)
    {
        Assert.Equal(sequence, session.HeadAtOpen.Sequence);
        Assert.Equal(lastRoot, session.HeadAtOpen.LastRootId);
        Assert.Equal(state, session.HeadAtOpen.AdmissionState.ToArray());
    }

    public static void AssertReceipt(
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
