using System.Buffers;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// The calls of a session that change its store: a "commit", a "removal" of receipts, a "save" of the base or a "move" of its
// position.
internal static class StoreChange
{
    // The table that only this call changes, and how, as a trigger names it.
    public static (string Table, string Event) RowsOf(string change) => change switch
    {
        "commit" => ("receipts", "INSERT"),
        "removal" => ("receipts", "DELETE"),
        "save" => ("base", "INSERT"),
        "move" => ("base_position", "UPDATE OF sequence"),
        _ => throw new ArgumentOutOfRangeException(nameof(change)),
    };

    // The same for the last statement of the call before its COMMIT, and the row that only this one writes.
    public static (string Table, string Event) LastRowsOf(string change) => change == "commit" ? ("journal", "INSERT") : RowsOf(change);

    public static string IsLastRow(string change, int values) => change switch
    {
        "commit" => $"NEW.sequence = {values}",
        "save" => $"NEW.root_id = {values}",
        _ => "true",
    };

    // How much of the change the store holds, beside what PrepareAsync wrote: its receipts, its rows or its position.
    public static async Task<long> StoredAsync(NpgsqlConnection connection, string store, string change)
    {
        var held = change == "move" ? $"SELECT sequence::bigint FROM {store}.base_position" : $"SELECT count(*) FROM {store}.{RowsOf(change).Table}";
        await using var read = new NpgsqlCommand(held, connection);
        return (long)(await read.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    // The count of the transactions of the base that the store holds; a new connection of the base is one of them.
    public static async Task<long> BaseTransactionsAsync(NpgsqlConnection connection, string store)
    {
        await using var read = new NpgsqlCommand($"SELECT generation FROM {store}.base_position", connection);
        return (long)(await read.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    // What a new store needs before the change: a removal needs a receipt, and a move a sequence to move to.
    public static async Task PrepareAsync(ILatticePersistenceSession session, string change, CancellationToken token)
    {
        if (change is "removal" or "move")
        {
            await SendAsync(session, "commit", 1, token);
        }
    }

    // The first commit of a store, or a save of its base, of the values given, each of half a statement: up to two make an
    // ordinary call, more a large one, with error barriers. A removal and a move carry none.
    public static Task SendAsync(ILatticePersistenceSession session, string change, int values, CancellationToken token)
    {
        var sent = Enumerable.Range(1, values).Select(n => (Id: (byte)n, Bytes: new ReadOnlySequence<byte>(new byte[Transfer.LargeGroupBytes / 2])));
        return change switch
        {
            "commit" => session.CommitAsync(0, values, new byte[] { 1 },
                sent.Select(value => new LatticePersistenceDecision(ProviderWrites.Admission(value.Id), new[] { value.Id }, value.Bytes)).ToArray(),
                ProgressReports.Ignored, token).AsTask(),
            "removal" => session.RemoveReceiptsAsync(ProviderWrites.Admission(1).OperationId.Generation, 1, token).AsTask(),
            "save" => session.SaveBaseAsync(default, sent.Select(value => new LatticeSavedRoot(1, new[] { value.Id }, value.Id, value.Bytes)).ToArray(),
                ProgressReports.Ignored, token).AsTask(),
            "move" => session.MoveBaseAsync(1, new byte[] { 1 }, token).AsTask(),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
    }

    // The statement the driver names for the error of PostgreSQL that failed a call, null when it names none. The provider
    // tells by it whether the error is the store's word that the transaction rolled back.
    public static string? StatementOf(Exception? failure)
    {
        while (failure is not null and not PostgresException)
        {
            failure = failure.InnerException;
        }

        return Assert.IsType<PostgresException>(failure).BatchCommand?.CommandText;
    }
}
