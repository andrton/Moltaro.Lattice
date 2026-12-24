using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A store that refuses one kind of call (StoreChange) until LiftAsync, from the first rows it writes, as a full disk does, or
// later: a trigger raises an error that names the store.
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
        RefusedAtEnum at = RefusedAtEnum.FirstRows, int values = 0)
    {
        var last = at == RefusedAtEnum.LastStatement;
        var (table, rows) = last ? StoreChange.LastRowsOf(change) : StoreChange.RowsOf(change);
        var trigger = at == RefusedAtEnum.Commit
            ? $"CREATE CONSTRAINT TRIGGER refuse AFTER {rows} ON {store}.{table} DEFERRABLE INITIALLY DEFERRED FOR EACH ROW"
            : $"CREATE TRIGGER refuse BEFORE {rows} ON {store}.{table} FOR EACH ROW";
        if (last)
        {
            trigger += $" WHEN ({StoreChange.IsLastRow(change, values)})";
        }

        var refusal = new StoreRefusal(connectionString, store, table);
        await refusal.ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION {store}.refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION '{refusal.Message}'; END $$;
            {trigger} EXECUTE FUNCTION {store}.refuse()
            """);
        return refusal;
    }

    public Task LiftAsync() => ExecuteAsync($"DROP TRIGGER refuse ON {_table}");

    // Runs the action once, at the moment the driver has read the refusal and before it reads on, until disposed: it then
    // throws the error inside itself, and nothing else outside it shows that moment.
    public IDisposable WhenRead(Action action) => new Reading(Message, action);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private sealed class Reading : IDisposable
    {
        private readonly string _message;
        private Action? _action;

        public Reading(string message, Action action)
        {
            _message = message;
            _action = action;
            AppDomain.CurrentDomain.FirstChanceException += OnThrown;
        }

        public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= OnThrown;

        private void OnThrown(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs thrown)
        {
            if (thrown.Exception is PostgresException error && error.MessageText == _message)
            {
                Interlocked.Exchange(ref _action, null)?.Invoke();
            }
        }
    }
}
