using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A store that refuses one kind of call from the first rows it writes, as a full disk does, until LiftAsync: a trigger
// raises an error that names the store.
internal sealed class StoreRefusal
{
    // Why a test of a call refused halfway is skipped.
    public const string EndNotMended = "The provider reads the rest of a large call that the store refused without a deadline, and takes a lost connection after it for a lost leadership.";

    private readonly string _connectionString;
    private readonly string _table;

    private StoreRefusal(string connectionString, string store, string table)
    {
        _connectionString = connectionString;
        _table = $"{store}.{table}";
        Message = $"refused by {store}";
    }

    public string Message { get; }

    // Refuses each "commit", "save" of the base or "move" of its position.
    public static async Task<StoreRefusal> OfAsync(string connectionString, string store, string call)
    {
        var (table, change) = call switch
        {
            "commit" => ("receipts", "INSERT"),
            "save" => ("base", "INSERT"),
            "move" => ("base_position", "UPDATE OF sequence"),
            _ => throw new ArgumentOutOfRangeException(nameof(call)),
        };
        var refusal = new StoreRefusal(connectionString, store, table);
        await refusal.ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION {store}.refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION '{refusal.Message}'; END $$;
            CREATE TRIGGER refuse BEFORE {change} ON {refusal._table} FOR EACH ROW EXECUTE FUNCTION {store}.refuse()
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
