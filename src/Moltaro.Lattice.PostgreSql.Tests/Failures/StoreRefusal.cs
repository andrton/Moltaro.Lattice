using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A store that refuses one kind of call (StoreChange) until LiftAsync: a trigger raises an error that names the store. Its
// code is one that leaves the connection open, P0001, unless a test gives another: a real shortage, as of a full disk
// (53100), also makes the driver end the connection.
internal sealed class StoreRefusal
{
    private readonly string _connectionString;
    private readonly string _table;

    private StoreRefusal(string connectionString, string store, string table)
    {
        _connectionString = connectionString;
        _table = $"{store}.{table}";
        Message = $"refused by {store}";
    }

    public string Message { get; }

    // values is how many values the call carries, for a refusal of its last statement (StoreChange.SendAsync).
    public static async Task<StoreRefusal> OfAsync(string connectionString, string store, string change,
        RefusedAtEnum at = RefusedAtEnum.FirstRows, int values = 0, string code = PostgresErrorCodes.RaiseException)
    {
        var last = at == RefusedAtEnum.LastStatement;
        var (table, rows) = at switch
        {
            RefusedAtEnum.ControlRow => ("control", "UPDATE"),
            RefusedAtEnum.LastStatement => StoreChange.LastRowsOf(change),
            _ => StoreChange.RowsOf(change),
        };
        var trigger = at == RefusedAtEnum.Commit
            ? $"CREATE CONSTRAINT TRIGGER refuse AFTER {rows} ON {store}.{table} DEFERRABLE INITIALLY DEFERRED FOR EACH ROW"
            : $"CREATE TRIGGER refuse BEFORE {rows} ON {store}.{table} FOR EACH ROW";
        if (last)
        {
            trigger += $" WHEN ({StoreChange.IsLastRow(change, values)})";
        }

        var refusal = new StoreRefusal(connectionString, store, table);
        await refusal.ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION {store}.refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION '{refusal.Message}' USING ERRCODE = '{code}'; END $$;
            {trigger} EXECUTE FUNCTION {store}.refuse()
            """);
        return refusal;
    }

    public Task LiftAsync() => ExecuteAsync($"DROP TRIGGER refuse ON {_table}");

    // Runs the call, and the action once, at the moment the driver has read the refusal and before it reads on.
    public Task WhenReadAsync(Action action, Func<Task> call) => ReadError.DuringAsync(error => error.MessageText == Message, action, call);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync(TestContext.Current.CancellationToken));
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
