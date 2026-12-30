using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A store that refuses once, at a row of a statement chosen for each step: a trigger counts the rows with a sequence,
// which no rollback takes back, and raises an error at the row of the plan. The places are the control row, the receipts,
// the journal, the end of a commit, the base and its position.
internal sealed class RandomRefusal(string connectionString, string store)
{
    public static readonly string[] OfCommit = ["control", "receipts", "journal", "commit"];

    public static readonly string[] OfCheckpoint = ["base", "position"];

    private readonly string _plan = $"{store}_refusal";

    private long _row;

    public async Task InstallAsync()
    {
        string Trigger(string place, string kind, string change, string table, string when = "") =>
            $"CREATE {kind} TRIGGER refuse_{place} {change} ON {store}.{table} {when} FOR EACH ROW EXECUTE FUNCTION {_plan}.refuse('{place}');";
        await RunAsync($"""
            CREATE SCHEMA {_plan};
            CREATE SEQUENCE {_plan}.rows;
            CREATE TABLE {_plan}.plan (place text, refused bigint);
            CREATE FUNCTION {_plan}.refuse() RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE at bigint := (SELECT refused FROM {_plan}.plan WHERE place = TG_ARGV[0]);
            BEGIN
                IF at IS NOT NULL AND nextval('{_plan}.rows') = at THEN
                    RAISE EXCEPTION 'refused by {store}';
                END IF;
                RETURN NEW;
            END $$;
            {Trigger("control", "", "BEFORE UPDATE", "control")}
            {Trigger("receipts", "", "BEFORE INSERT", "receipts")}
            {Trigger("journal", "", "BEFORE INSERT", "journal")}
            {Trigger("commit", "CONSTRAINT", "AFTER INSERT", "receipts", "DEFERRABLE INITIALLY DEFERRED")}
            {Trigger("base", "", "BEFORE INSERT", "base")}
            {Trigger("position", "", "BEFORE UPDATE OF sequence", "base_position")}
            """);
    }

    // Refuses the row given, counted from 1, that the place meets from now on; null for no refusal.
    public async Task PlanAsync(string? place, long row)
    {
        _row = row;
        await RunAsync($"DELETE FROM {_plan}.plan; SELECT setval('{_plan}.rows', 1, false)" +
            (place is null ? "" : $"; INSERT INTO {_plan}.plan VALUES ('{place}', {row})"));
    }

    // Whether the store has refused since the last plan.
    public async Task<bool> RefusedAsync() => await RunAsync(
        $"SELECT is_called AND last_value >= {_row} AND EXISTS (SELECT FROM {_plan}.plan) FROM {_plan}.rows") is true;

    private async Task<object?> RunAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
