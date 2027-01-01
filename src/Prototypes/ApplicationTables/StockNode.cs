using System.Diagnostics;
using Moltaro.Lattice;
using Moltaro.Lattice.Access;
using Npgsql;

namespace ApplicationTables;

// One API node: reads balances from its own memory, writes them with the application's SQL.
internal sealed class StockNode(ILatticeDatabase database, StockTables tables, MarkBoard board, StockCounters counters, bool compareWithTable)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly ILatticeSet<StockBalance> _balances = database.Set<StockBalance>();

    public ILatticeDatabase Database => database;

    // Another node, to see what its memory holds at the moment of a commit here.
    public StockNode? Other { get; set; }

    public static async Task<StockNode> OpenAsync(Uri master, StockTables tables, MarkBoard board, StockCounters counters, bool compareWithTable)
    {
        var child = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "stock",
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master,
            LongestReconnectPause = TimeSpan.FromMilliseconds(200),
        });
        return new StockNode(child, tables, board, counters, compareWithTable);
    }

    public StockBalance? Get(string id) => _balances.Get(id);

    // Moves a quantity from one place to another; without a place on one side it is a receipt or an issue.
    public async Task<(OutcomeEnum Outcome, OperationTimes Times)> MoveAsync(string product, string? from, string? to, long quantity, FaultEnum fault)
    {
        var times = new OperationTimes();
        while (true)
        {
            var outcome = await TryMoveAsync(product, from, to, quantity, fault, times);
            if (outcome is { } final)
            {
                return (final, times);
            }

            // What the memory held was behind the table. The mark of that change is on its way.
            fault = FaultEnum.None;
            await Task.Delay(5);
        }
    }

    private async Task<OutcomeEnum?> TryMoveAsync(string product, string? from, string? to, long quantity, FaultEnum fault, OperationTimes times)
    {
        long? mark = null;
        var committing = false;
        try
        {
            var start = Stopwatch.GetTimestamp();
            await using var handle = await database.Locks.AcquireExclusiveAsync($"stock:{product}");
            times.Lock += Stopwatch.GetElapsedTime(start);
            start = Stopwatch.GetTimestamp();

            var changes = new List<(StockBalance Read, long Change)>(2);
            foreach (var (place, change) in new[] { (from, -quantity), (to, quantity) })
            {
                if (place is null)
                {
                    continue;
                }

                if (_balances.Get($"{product}/{place}") is not { } balance)
                {
                    return OutcomeEnum.NotSaved;
                }

                changes.Add((balance, change));
            }

            if (compareWithTable)
            {
                await CompareAsync(changes);
            }

            if (fault == FaultEnum.LosesLock)
            {
                await handle.DisposeAsync();
                await Task.Delay(Random.Shared.Next(12));
            }

            if (changes.Any(change => change.Read.Quantity + change.Change < 0))
            {
                return await IsCurrentAsync(changes) ? OutcomeEnum.Refused : null;
            }

            mark = await tables.SaveAsync(changes, () =>
            {
                if (fault == FaultEnum.StopsBeforeCommit)
                {
                    throw new OperationCanceledException();
                }

                committing = true;
                return Task.CompletedTask;
            });
            times.Save += Stopwatch.GetElapsedTime(start);
            if (mark is null)
            {
                Interlocked.Increment(ref counters.Conflicts);
                return null;
            }

            Interlocked.Increment(ref counters.Commits);
            if (Other?.Get(changes[0].Read.Id) is { } seen && seen.RowVersion <= changes[0].Read.RowVersion)
            {
                Interlocked.Increment(ref counters.OtherNodeBehindAtCommit);
            }

            if (fault == FaultEnum.StopsAfterCommit)
            {
                return OutcomeEnum.SavedLate;
            }

            start = Stopwatch.GetTimestamp();
            await database.WaitForPositionAsync(await board.WaitAsync(mark.Value, Patience), Patience);
            times.Visible += Stopwatch.GetElapsedTime(start);
            return OutcomeEnum.Done;
        }
        catch (Exception failure) when (failure is LatticeException or NpgsqlException or OperationCanceledException or TimeoutException or IOException)
        {
            counters.Failures.AddOrUpdate(NameOf(failure), 1, (_, count) => count + 1);
            if (mark is not null)
            {
                return OutcomeEnum.SavedLate;
            }

            return committing ? OutcomeEnum.Unknown : OutcomeEnum.NotSaved;
        }
    }

    private static string NameOf(Exception failure) => failure switch
    {
        LatticeException lattice => $"Lattice {lattice.Error}",
        PostgresException postgres => $"PostgreSQL {postgres.SqlState}",
        _ => failure.GetType().Name,
    };

    // A refusal says something to the user too, so it must not rest on a memory that is behind.
    private async Task<bool> IsCurrentAsync(List<(StockBalance Read, long Change)> changes)
    {
        if (await DiffersAsync(changes))
        {
            Interlocked.Increment(ref counters.WrongRefusalsPrevented);
            return false;
        }

        return true;
    }

    // The question of the experiment: does a node that was just given the lock hold what the table holds?
    private async Task CompareAsync(List<(StockBalance Read, long Change)> changes)
    {
        Interlocked.Increment(ref counters.Grants);
        if (await DiffersAsync(changes))
        {
            Interlocked.Increment(ref counters.StaleAtGrant);
        }
    }

    private async Task<bool> DiffersAsync(List<(StockBalance Read, long Change)> changes)
    {
        var stored = await tables.ReadAsync([.. changes.Select(change => change.Read.Id)]);
        return changes.Any(change => stored.Single(row => row.Id == change.Read.Id).RowVersion != change.Read.RowVersion);
    }
}
