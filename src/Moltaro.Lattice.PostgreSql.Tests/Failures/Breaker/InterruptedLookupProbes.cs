using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;

// Probes against "a lookup answers for each operation asked for, in its place, or fails": random questions with
// operations that have no receipt and operations asked for twice, whose token or whose connection ends at a random moment.
// The question after an interrupted one is never answered with what was left of it.
public sealed class InterruptedLookupProbes(PostgreSqlDatabase database, ITestOutputHelper output) : IClassFixture<PostgreSqlDatabase>
{
    // Raised by hand for a long run.
    private static readonly int Rounds = LongRun.Number("LATTICE_BREAKER_ROUNDS", 60);

    private static readonly int Seed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    // A round took 10 ms on a quiet computer and 62 ms on a busy one.
    private static readonly TimeSpan RunBound = (2 * TestWait.Bound) + (Rounds * TimeSpan.FromMilliseconds(200));

    // Every third operation has no receipt.
    private static readonly LatticePersistenceAdmission[] _known = [.. Enumerable.Range(1, 240).Select(value => ProviderWrites.Admission((byte)value))];

    [PostgreSqlFact]
    public async Task A_lookup_ended_at_any_moment_fails_and_no_later_one_is_answered_with_its_rest()
    {
        using var bound = new CancellationTokenSource(RunBound);
        try
        {
            await AskAsync(bound);
        }
        catch (OperationCanceledException exception) when (bound.IsCancellationRequested)
        {
            throw new TimeoutException($"Seed {Seed}: the {Rounds} rounds did not end within the bound of {RunBound}.", exception);
        }
    }

    private async Task AskAsync(CancellationTokenSource bound)
    {
        var random = new Random(Seed);
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var provider = new LatticePostgreSqlProvider(proxy.ConnectionString, "interrupted_lookup");
        var session = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, bound.Token);
        var decisions = _known.Where((_, place) => place % 3 != 0).Select(admission => new LatticePersistenceDecision(admission, admission.Fingerprint[..1], null)).ToArray();
        await session.CommitAsync(0, 0, new byte[] { 1 }, decisions, ProgressReports.Ignored, bound.Token);
        var (answered, cancelled, lost, refused) = (0, 0, 0, 0);

        for (var round = 0; round < Rounds; round++)
        {
            var asked = Enumerable.Range(0, random.Next(4) == 0 ? random.Next(3) : random.Next(1, 400)).Select(_ => random.Next(_known.Length)).ToArray();
            using var token = CancellationTokenSource.CreateLinkedTokenSource(bound.Token);
            var moment = TimeSpan.FromMicroseconds(random.Next(0, 3_000));
            var ending = Task.CompletedTask;
            switch (random.Next(8))
            {
                case 0 or 1 or 2:
                    token.CancelAfter(moment);
                    break;
                case 3 when random.Next(4) == 0:
                    ending = Task.Run(async () =>
                    {
                        await Task.Delay(moment, bound.Token);
                        proxy.Cut();
                    });
                    break;
            }

            try
            {
                var found = await session.FindReceiptsAsync(asked.Select(place => _known[place].OperationId).ToArray(), token.Token).AsTask().WaitAsync(bound.Token);
                Expect(asked, found, round);
                answered++;
            }
            catch (OperationCanceledException) when (!bound.IsCancellationRequested)
            {
                Assert.True(token.IsCancellationRequested, $"Seed {Seed}, round {round}: a lookup nobody cancelled was cancelled.");
                cancelled++;
            }
            catch (LatticeException error) when (error.Error == LatticeErrorEnum.LeadershipLost)
            {
                lost++;
                await ending;
                proxy.Restore();
                await session.CloseAsync(bound.Token);

                // A lookup returns at its token, and its connection goes behind it: the close does not wait for that.
                await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync("interrupted_lookup"),
                    "The connection of the interrupted lookup still holds the store.");
                session = await provider.OpenAsync(null, AnyCatalog.Accepted, 0, bound.Token);
            }
            catch (LatticeException error) when (error.Error == LatticeErrorEnum.Unavailable)
            {
                refused++;
            }

            await ending;
            proxy.Restore();
        }

        output.WriteLine($"Seed {Seed}: {answered} answered, {cancelled} cancelled, {lost} lost the leadership, {refused} failed otherwise.");
        Assert.True(answered > 0 && cancelled > 0 && lost > 0);
        await session.CloseAsync(bound.Token);
    }

    private static void Expect(int[] asked, IReadOnlyList<LatticePersistenceReceipt?> found, int round)
    {
        Assert.True(asked.Length == found.Count, $"Seed {Seed}, round {round}: {asked.Length} operations and {found.Count} answers.");
        for (var place = 0; place < asked.Length; place++)
        {
            var expected = asked[place] % 3 == 0 ? default(LatticeOperationId?) : _known[asked[place]].OperationId;
            Assert.True(expected == found[place]?.Admission.OperationId, $"Seed {Seed}, round {round}: the answer at {place} is that of another operation, or missing.");
            Assert.True(found[place] is not { } receipt || receipt.Outcome.Span.SequenceEqual(_known[asked[place]].Fingerprint.Span[..1]), $"Seed {Seed}, round {round}: a foreign outcome at {place}.");
        }
    }
}
