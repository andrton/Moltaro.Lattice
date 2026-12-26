using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;
using static Moltaro.Lattice.TestSupport.Persistence.ProviderFailures;
using static Moltaro.Lattice.TestSupport.Persistence.ProviderWrites;

namespace Moltaro.Lattice.TestSupport.Persistence;

// The lookup of receipts (ILatticePersistenceSession.FindReceiptsAsync), and the removal of those of retired
// generations (RemoveReceiptsAsync): the generation given goes with every one below it and never one above it, no more
// receipts than the limit go in one call, and a session that no longer leads removes nothing. Each scenario starts
// with a fresh store.
internal static class ProviderReceipts
{
    // More operations than a group of the engine has (CommitGroup.MaxOperations, 32), every third without a receipt.
    private const int ManyOperations = 100;

    public static async Task LookupAsync(ILatticePersistenceProvider provider)
    {
        var admissions = Enumerable.Range(1, ManyOperations).Select(value => ProviderWrites.Admission((byte)value)).ToArray();
        var stored = admissions.Where((_, place) => place % 3 != 0).ToArray();
        var (committed, rejected, absent) = (stored[0], stored[1], admissions[0]);
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.Empty(await session.FindReceiptsAsync(default, token));
            Assert.Equal([null], await session.FindReceiptsAsync(new[] { committed.OperationId }, token));

            var decisions = stored.Select((admission, place) => place == 0 ? Success(admission) : Rejection(admission)).ToArray();
            Assert.Equal(1ul, await session.CommitAsync(0, 1, new byte[] { 1 }, decisions, ProgressReports.Ignored, token));
        }, create: true);

        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.Empty(await session.FindReceiptsAsync(default, token));
            Expect([committed], await LookUpAsync(session, [committed], token), stored);
            Expect([absent], await LookUpAsync(session, [absent], token), stored);
            Expect([rejected, committed, absent, committed, absent],
                await LookUpAsync(session, [rejected, committed, absent, committed, absent], token), stored);

            // In the order asked for, which is not the order of the commit, nor of the text of the IDs.
            LatticePersistenceAdmission[] many = [.. admissions.Reverse(), .. admissions];
            Expect(many, await LookUpAsync(session, many, token), stored);
        });
    }

    public static async Task RemovalAsync(ILatticePersistenceProvider provider)
    {
        var first = Admission(1, generation: 1);
        var second = Admission(2, generation: 2);
        var third = Admission(3, generation: 2);
        var fourth = Admission(4, generation: 3);
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 },
                new[] { Rejection(first), Rejection(second), Rejection(third), Rejection(fourth) }, ProgressReports.Ignored, token));

            // Through the generation of the second and the third: a limit one below the three receipts at or below
            // it, then the one left, then none; the fourth, of the generation above, stays.
            Assert.Equal(2, await session.RemoveReceiptsAsync(third.OperationId.Generation, 2, token));
            Assert.Equal(1, await CountAsync(session, [first, second, third], token));
            Assert.Equal(1, await session.RemoveReceiptsAsync(third.OperationId.Generation, 2, token));
            Assert.Equal(0, await session.RemoveReceiptsAsync(third.OperationId.Generation, 2, token));
            Assert.Equal(0, await CountAsync(session, [first, second, third], token));
            Assert.NotNull(await session.FindReceiptAsync(fourth.OperationId, token));
        }, create: true);

        var fifth = Admission(5, generation: 4);
        var sixth = Admission(6, generation: 4);
        var seventh = Admission(7, generation: 5);
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 2 },
                new[] { Rejection(fifth), Rejection(sixth), Rejection(seventh) }, ProgressReports.Ignored, token));

            // Through the generation of the fifth and the sixth, with a limit exactly at the three receipts at or
            // below it: the generation itself goes, the one above it stays.
            Assert.Equal(3, await session.RemoveReceiptsAsync(sixth.OperationId.Generation, 3, token));
            Assert.Equal(0, await CountAsync(session, [fourth, fifth, sixth], token));
            Assert.NotNull(await session.FindReceiptAsync(seventh.OperationId, token));
            Assert.Equal(0, await session.RemoveReceiptsAsync(sixth.OperationId.Generation, 3, token));
        });

        // The removals are durable and leave the head as the commits left it.
        await InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal(0ul, session.HeadAtOpen.Sequence);
            Assert.Equal([2], session.HeadAtOpen.AdmissionState.ToArray());
            Assert.Equal(0, await CountAsync(session, [first, second, third, fourth, fifth, sixth], token));
            Assert.NotNull(await session.FindReceiptAsync(seventh.OperationId, token));
            Assert.Equal(1, await session.RemoveReceiptsAsync(seventh.OperationId.Generation, 1, token));
            Assert.Null(await session.FindReceiptAsync(seventh.OperationId, token));
        });
    }

    // The provider supplies how its leadership session is ended from outside while the master lives, as for
    // ProviderFailures.KindsAsync.
    public static async Task LostLeadershipAsync(ILatticePersistenceProvider provider, Func<Task> endSession)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        var token = limit.Token;
        var retired = Admission(1, generation: 1);
        var session = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, token);
        try
        {
            Assert.Equal(0ul, await session.CommitAsync(0, 0, new byte[] { 1 }, new[] { Rejection(retired) }, ProgressReports.Ignored, token));

            await endSession();
            await TakeAndReleaseAsync(provider, token);
            Assert.False(await ConfirmAsync(session, token));
            var lost = await Assert.ThrowsAsync<LatticeException>(() => session.RemoveReceiptsAsync(retired.OperationId.Generation, 10, token).AsTask());
            Assert.Equal(LatticeErrorEnum.LeadershipLost, lost.Error);
        }
        finally
        {
            await session.CloseAsync(token);
        }

        await InSessionAsync(provider, async (next, nextToken) =>
            Assert.NotNull(await next.FindReceiptAsync(retired.OperationId, nextToken)));
    }

    private static ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> LookUpAsync(ILatticePersistenceSession session,
        LatticePersistenceAdmission[] asked, CancellationToken token) =>
        session.FindReceiptsAsync(asked.Select(admission => admission.OperationId).ToArray(), token);

    // One element for each operation asked for, in its place: its own receipt, or none when none is stored.
    private static void Expect(LatticePersistenceAdmission[] asked, IReadOnlyList<LatticePersistenceReceipt?> receipts,
        LatticePersistenceAdmission[] stored)
    {
        Assert.Equal(asked.Length, receipts.Count);
        for (var place = 0; place < asked.Length; place++)
        {
            var expected = Array.FindIndex(stored, admission => admission.OperationId == asked[place].OperationId);
            if (expected < 0)
            {
                Assert.Null(receipts[place]);
                continue;
            }

            AssertReceipt(receipts[place], asked[place],
                expected == 0 ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Rejected, expected == 0 ? 1ul : null, [1]);
        }
    }

    // An admission of an operation of the generation given, with the suffix of its ID. The ID is read from its text
    // form, the one public way to give an ID a generation; the suite then takes the generation from the ID.
    private static LatticePersistenceAdmission Admission(byte suffix, long generation) =>
        ProviderWrites.Admission(suffix) with
        {
            OperationId = LatticeOperationId.Parse($"ffffffffffffffff-{generation:x16}-{suffix:x32}"),
        };

    // A decision that rejected the operation: a receipt without a journal entry.
    private static LatticePersistenceDecision Rejection(LatticePersistenceAdmission admission) =>
        new(admission, new byte[] { 1 }, null);

    // How many of the operations still have a receipt.
    private static async Task<int> CountAsync(ILatticePersistenceSession session, LatticePersistenceAdmission[] admissions,
        CancellationToken token)
    {
        var count = 0;
        foreach (var admission in admissions)
        {
            if (await session.FindReceiptAsync(admission.OperationId, token) is not null)
            {
                count++;
            }
        }

        return count;
    }
}
