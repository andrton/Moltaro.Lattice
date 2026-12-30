using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage.Probes;

// A probe against "two opens of one stored state never share a number, and the number only goes up", and
// against "a leadership ends at its last commit" (ILatticePersistenceProvider.OpenAsync): several masters compete for one
// store with pauses between their opens. At random an open is refused by its check or cancelled at any stage, and a session
// is ended before, during or after a commit and then takes the store back or finds it taken. The receipts say who sent each
// commit, and the line of the store has to name the same leadership for it.
public sealed class CompetingOpenProbes(PostgreSqlDatabase database, ITestOutputHelper output) : IClassFixture<PostgreSqlDatabase>
{
    private const string Store = "competing_opens";

    private const int Masters = 4;

    private static readonly TimeSpan Racing = TimeSpan.FromSeconds(10);

    // Every open that led the store: its number, and when it began and ended, counted across all masters.
    private readonly ConcurrentQueue<(long Number, long Began, long Ended)> _opens = [];

    // The leadership that sent each commit, and the commits its session confirmed.
    private readonly ConcurrentDictionary<string, long> _sentBy = [];

    private readonly ConcurrentDictionary<string, ulong> _confirmed = [];

    private long _moment;

    private int _refusals;

    private int _takenBack;

    private bool Competed => _opens.Count > Masters && Volatile.Read(ref _refusals) > 0 && !_confirmed.IsEmpty;

    [PostgreSqlFact]
    public async Task Competing_opens_take_ascending_numbers_and_the_line_names_the_leadership_that_sent_every_commit()
    {
        var seed = Environment.TickCount;
        output.WriteLine($"Seed {seed}");
        await ProviderWrites.InSessionAsync(database.Provider(Store), (_, _) => Task.CompletedTask, create: true, nonce: 1);

        var racing = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, Masters).Select(master => Task.Run(async () =>
        {
            var random = new Random(seed + master);

            // Where an open takes seconds, the masters race on until they have competed.
            while (racing.Elapsed < Racing || (!Competed && racing.Elapsed < TestWait.Bound))
            {
                await LeadAsync(random);
                await Task.Delay(random.Next(300));
            }
        }))).WaitAsync(TestWait.Bound + TestWait.Bound, TestContext.Current.CancellationToken);

        output.WriteLine($"{_opens.Count} opens led the store and {_refusals} did not, {_sentBy.Count} commits were sent and {_confirmed.Count} confirmed, {_takenBack} times a session took the store back.");
        Assert.True(Competed, "The masters did not compete.");
        ExpectAscending();

        // A cancelled open drops its connection, and the store is free a moment later.
        await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(Store), "A master that has ended still holds the store.");
        await ExpectWritersAsync();
    }

    private async Task LeadAsync(Random random)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        if (random.Next(3) == 0)
        {
            opening.CancelAfter(random.Next(1, 60));
        }

        var refuses = random.Next(6) == 0;
        var nonce = (uint)random.NextInt64(1L << 32);
        var began = Interlocked.Increment(ref _moment);
        ILatticePersistenceSession session;
        try
        {
            session = await database.Provider(Store).OpenAsync(null, _ =>
            {
                if (refuses)
                {
                    throw new LatticeException(LatticeErrorEnum.InvalidSchema, "Refused by the probe.");
                }
            }, nonce, opening.Token);
        }
        catch (Exception error) when (error is LatticeException or OperationCanceledException)
        {
            Assert.False(limit.IsCancellationRequested, "An open did not end within the bound.");
            Interlocked.Increment(ref _refusals);
            return;
        }

        var line = session.HeadAtOpen.Leaderships.ToArray();
        var number = line[^1].Number;
        _opens.Enqueue((number, began, Interlocked.Increment(ref _moment)));
        Assert.Equal(nonce, (uint)number);
        Assert.Equal(session.HeadAtOpen.Sequence, line[^1].StartSequence);
        for (var place = 1; place < line.Length; place++)
        {
            Assert.True(line[place - 1].Number < line[place].Number && line[place - 1].StartSequence < line[place].StartSequence, "The line does not ascend.");
        }

        await WriteAsync(session, number, random, limit.Token);
        await Record.ExceptionAsync(() => session.CloseAsync(limit.Token).AsTask());
        Assert.False(limit.IsCancellationRequested, "A close did not end within the bound.");
    }

    private async Task WriteAsync(ILatticePersistenceSession session, long number, Random random, CancellationToken token)
    {
        var (sequence, root) = (session.HeadAtOpen.Sequence, session.HeadAtOpen.LastRootId);
        for (var commits = random.Next(4); commits > 0; commits--)
        {
            // Ends the session of whoever leads the store at that moment, before the commit or beside it.
            var ending = random.Next(3) == 0 ? database.EndLeadershipAsync(Store) : Task.FromResult(false);
            if (random.Next(2) == 0)
            {
                await ending;
            }

            var id = $"ffffffffffffffff-0000000000000001-{Guid.NewGuid():N}";
            var admitted = DateTimeOffset.UnixEpoch.AddTicks(1);
            var admission = new LatticePersistenceAdmission(LatticeOperationId.Parse(id), new byte[32], admitted, admitted.AddTicks(1));
            var decision = new LatticePersistenceDecision(admission, new byte[] { 1 }, new ReadOnlySequence<byte>(new byte[] { 2 }));
            _sentBy[id] = number;
            try
            {
                sequence = await session.CommitAsync(sequence, ++root, new byte[] { 1 }, new[] { decision }, ProgressReports.Ignored, token);
                _confirmed[id] = sequence;
            }
            catch (LatticeException)
            {
                await ending;
                if (!await TakesBackAsync(session, token))
                {
                    return;
                }

                Interlocked.Increment(ref _takenBack);
                try
                {
                    if (await session.FindReceiptAsync(admission.OperationId, token) is { } receipt)
                    {
                        sequence = receipt.Sequence!.Value;
                        _confirmed[id] = sequence;
                    }
                    else
                    {
                        root--;
                    }
                }
                catch (LatticeException)
                {
                    return;
                }
            }

            await ending;
        }
    }

    // Whether the session leads the store again; while another one holds it, that is not decided yet.
    private static async Task<bool> TakesBackAsync(ILatticePersistenceSession session, CancellationToken token)
    {
        while (true)
        {
            try
            {
                return await session.ConfirmLeadershipAsync(token);
            }
            catch (LatticeException)
            {
                await Task.Delay(1, token);
            }
        }
    }

    private void ExpectAscending()
    {
        var opens = _opens.OrderBy(open => open.Number).ToArray();
        for (var place = 1; place < opens.Length; place++)
        {
            Assert.True(opens[place - 1].Number >> 32 < opens[place].Number >> 32, $"Two opens took the place {opens[place].Number >> 32} in the order.");
            Assert.True(opens[place - 1].Began < opens[place].Ended, "A later open took a lower number.");
        }
    }

    private async Task ExpectWritersAsync()
    {
        LatticePersistenceLeadership[] line = [];
        await ProviderWrites.InSessionAsync(database.Provider(Store), (session, _) =>
        {
            line = session.HeadAtOpen.Leaderships.ToArray();
            return Task.CompletedTask;
        });
        Assert.True(_opens.Max(open => open.Number) >> 32 < line[^1].Number >> 32, "The last open did not take the highest number.");

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var receipts = new NpgsqlCommand($"SELECT operation_id, sequence FROM {Store}.receipts ORDER BY sequence", connection);
        await using var reader = await receipts.ExecuteReaderAsync();
        var stored = 0;
        while (await reader.ReadAsync())
        {
            var (id, sequence) = (reader.GetString(0), (ulong)reader.GetDecimal(1));
            Assert.Equal((ulong)++stored, sequence);
            if (_confirmed.Remove(id, out var confirmed))
            {
                Assert.Equal(confirmed, sequence);
            }

            if (sequence > line[0].StartSequence)
            {
                Assert.Equal(_sentBy[id], line.Last(leadership => leadership.StartSequence < sequence).Number);
            }
        }

        Assert.Empty(_confirmed);
    }
}
