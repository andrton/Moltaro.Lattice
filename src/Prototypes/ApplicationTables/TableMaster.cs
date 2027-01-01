using Moltaro.Lattice;
using Npgsql;

namespace ApplicationTables;

// The master: loads the tables when it opens and then follows the marks. It saves nothing of its own.
internal sealed class TableMaster : IAsyncDisposable
{
    // How often it looks without a notification, for one that was lost with its connection.
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    private readonly StockTables _tables;
    private readonly MarkBoard _board;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private Task _listening = Task.CompletedTask;
    private Task _following = Task.CompletedTask;

    private TableMaster(ILatticeDatabase database, StockTables tables, MarkBoard board)
    {
        Database = database;
        _tables = tables;
        _board = board;
    }

    public ILatticeDatabase Database { get; }

    public static async Task<TableMaster> OpenAsync(StockTables tables, MarkBoard board, Uri listenUri)
    {
        var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "stock",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = StockBalance.Schema,
            ListenUri = listenUri,
        });
        var master = new TableMaster(database, tables, board);

        // The master accepts children while it is still empty. One batch makes the load atomic: a child holds
        // nothing or everything, and a node takes "nothing" for "not loaded yet".
        while (!await master.ApplyAsync(all: true))
        {
        }

        master._listening = master.ListenAsync();
        master._following = master.FollowAsync();
        return master;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_listening, _following);
        await Database.DisposeAsync();
    }

    private async Task FollowAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(Interval, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await ApplyAsync(all: false);
        }
    }

    // One snapshot: every mark there is, and the rows they name. Published as one batch; only then are the marks
    // removed, so that a stop in between repeats the work and loses nothing. False when PostgreSQL failed.
    private async Task<bool> ApplyAsync(bool all)
    {
        try
        {
            var (marks, balances) = await _tables.SnapshotAsync(all, _stop.Token);
            if (balances.Count == 0)
            {
                return true;
            }

            using var batch = Database.CreateWriteBatch();
            foreach (var balance in balances)
            {
                batch.Upsert(balance);
            }

            var published = await batch.CommitAsync(CancellationToken.None);
            marks.ForEach(mark => _board.Published(mark, published.Position));
            await _tables.RemoveMarksAsync(marks, _stop.Token);
            return true;
        }
        catch (Exception failure) when (failure is NpgsqlException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _tables.Source.OpenConnectionAsync(_stop.Token);
                connection.Notification += (_, _) => Signal();
                await using (var listen = new NpgsqlCommand($"LISTEN {StockTables.Channel}", connection))
                {
                    await listen.ExecuteNonQueryAsync(_stop.Token);
                }

                while (true)
                {
                    await connection.WaitAsync(_stop.Token);
                }
            }
            catch (Exception failure) when (failure is NpgsqlException or OperationCanceledException or IOException)
            {
            }
        }
    }

    private void Signal()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }
}
