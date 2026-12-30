using System.Buffers;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The provider sends every command without a command timeout, so what a network gone silent must not hold for ever has a
// bound of the provider's own, or the token of its call (docs/design/milestone-1-engine-contract.md, "How a failure of
// the store ends").
public sealed class SilentStoreTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The connect timeout of the provider's connections, which bounds the creation of a partition as well, and twice
    // which the cancel request of Npgsql waits for a server that says nothing: the default of Npgsql, not the minute that
    // the connection string of the tests gives (PostgreSqlLane).
    private static readonly int ConnectSeconds = new NpgsqlConnectionStringBuilder().Timeout;

    // The sequences of one partition of the journal, 2^18 (docs/design/checkpoint-and-load.md). From the commit that
    // reaches the half of the last partition on, the next one is missing.
    private const ulong Span = 1UL << 18;

    private static readonly LatticeSavedRoot[] _roots = [new(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>([1]))];

    // The creation runs in the background and has the maintenance connection to itself: one that waited without an end
    // would hold every later save of the base.
    [PostgreSqlFact]
    public async Task A_creation_of_a_partition_that_never_reached_the_store_ends_so_that_the_base_is_saved_and_is_made_up_for_later()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var provider = await BeforeHalfAsync(proxy, "lost_request");

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.SaveBaseAsync(default, _roots, ProgressReports.Ignored, token);
            proxy.StallLast();
            await CommitAsync(session, Span / 2, 1, token);
            await Eventually.HoldsAsync(() => proxy.HeldBytes > 0, "The creation of the next partition did not begin.");
            proxy.Restore();

            await session.SaveBaseAsync(default, _roots, ProgressReports.Ignored, token);
            Assert.Equal(1L, await PartitionsAsync("lost_request"));

            await session.MoveBaseAsync(Span / 2, new byte[] { 1 }, token);
            Assert.Equal(2L, await PartitionsAsync("lost_request"));
        });
    }

    // The session does not know of the partition the store has: a creation that stopped at it would leave the journal
    // without the partitions after it, and the commits that reach them would fail.
    [PostgreSqlFact]
    public async Task A_creation_of_a_partition_whose_reply_is_lost_does_not_keep_the_next_partition_from_being_created()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var provider = await BeforeHalfAsync(proxy, "lost_reply");

        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.SaveBaseAsync(default, _roots, ProgressReports.Ignored, token);
            proxy.DropRepliesOfLast();
            await CommitAsync(session, Span / 2, 1, token);
            await Eventually.HoldsAsync(async _ => await PartitionsAsync("lost_reply") == 2, "The next partition was not created.");

            await session.SaveBaseAsync(default, _roots, ProgressReports.Ignored, token);
            await session.MoveBaseAsync(Span / 2, new byte[] { 1 }, token);
            await MoveSequenceAsync("lost_reply", Span + (Span / 2) - 1);
            await CommitAsync(session, Span + (Span / 2), 2, token);
            await Eventually.HoldsAsync(async _ => await PartitionsAsync("lost_reply") == 3, "The partition after it was not created.");
        });
    }

    // The engine leaves a read before its end when it fails, as when the base does not fit its budget.
    [PostgreSqlFact]
    public async Task A_read_of_the_base_left_before_its_end_ends_by_its_token_once_the_store_says_nothing()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var token = TestContext.Current.CancellationToken;
        var session = await Provider(proxy, "left_read").OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, token);

        // Far more than the sockets hold.
        var image = new byte[1024 * 1024];
        new Random(1).NextBytes(image);
        for (var root = 1; root <= 32; root++)
        {
            await session.SaveBaseAsync(default, new[] { new LatticeSavedRoot(1, new[] { (byte)root }, root, new ReadOnlySequence<byte>(image)) },
                ProgressReports.Ignored, token);
        }

        using var bound = new CancellationTokenSource();
        var rows = session.ReadBaseAsync(bound.Token).GetAsyncEnumerator(bound.Token);
        Assert.True(await rows.MoveNextAsync());
        proxy.DropReplies();
        bound.CancelAfter(TimeSpan.FromSeconds(1));

        await rows.DisposeAsync().AsTask().WaitAsync(TestWait.Bound, token);

        await Record.ExceptionAsync(() => session.CloseAsync(bound.Token).AsTask());
    }

    private static LatticePostgreSqlProvider Provider(NetworkProxy proxy, string store) =>
        new(new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { Timeout = ConnectSeconds }.ConnectionString, store);

    // A store with one partition, one commit before its half.
    private async Task<LatticePostgreSqlProvider> BeforeHalfAsync(NetworkProxy proxy, string store)
    {
        var provider = Provider(proxy, store);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        await MoveSequenceAsync(store, (Span / 2) - 1);
        Assert.Equal(1L, await PartitionsAsync(store));
        return provider;
    }

    private static async Task CommitAsync(ILatticePersistenceSession session, ulong sequence, byte write, CancellationToken token) =>
        Assert.Equal(sequence, await session.CommitAsync(sequence - 1, 1, new byte[] { 2 },
            new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));

    private async Task<long> PartitionsAsync(string store) =>
        (long)(await RunAsync($"SELECT count(*) FROM pg_inherits WHERE inhparent = '{store}.journal'::regclass"))!;

    private async Task MoveSequenceAsync(string store, ulong sequence) =>
        await RunAsync($"UPDATE {store}.control SET sequence = {sequence}");

    private async Task<object?> RunAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
