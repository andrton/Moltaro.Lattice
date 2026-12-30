using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

public sealed class InitializationTests
{
    [PostgreSqlFact]
    public async Task Losing_the_session_before_commit_rolls_back_the_whole_store()
    {
        await using var server = await PostgreSqlContainer.StartAsync();
        await using var observer = new NpgsqlConnection(server.ConnectionString);
        await SystemPort.AskAsync(() => observer.OpenAsync());

        // On this isolated server interrupt the opening backend after it creates both tables.
        // The sequence survives rollback and proves the disconnect happened at that point.
        await using var interrupt = new NpgsqlCommand("""
            CREATE SEQUENCE interrupted;
            CREATE FUNCTION interrupt_creation() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF to_regclass('inventory.catalog') IS NOT NULL AND
                   to_regclass('inventory.leadership') IS NOT NULL THEN
                    PERFORM nextval('public.interrupted');
                    PERFORM pg_terminate_backend(pg_backend_pid());
                END IF;
            END $$;
            CREATE EVENT TRIGGER interrupt_creation ON ddl_command_end
                WHEN TAG IN ('CREATE TABLE') EXECUTE FUNCTION interrupt_creation()
            """, observer);
        await interrupt.ExecuteNonQueryAsync();

        var provider = new LatticePostgreSqlProvider(server.ConnectionString, "inventory");
        var failure = await Assert.ThrowsAsync<LatticeException>(async () =>
            await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, default));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);

        await using var check = new NpgsqlCommand("""
            SELECT is_called AND to_regnamespace('inventory') IS NULL FROM interrupted
            """, observer);
        Assert.True(Assert.IsType<bool>(await check.ExecuteScalarAsync()));

        await using var resume = new NpgsqlCommand("DROP EVENT TRIGGER interrupt_creation", observer);
        await resume.ExecuteNonQueryAsync();
        var first = await provider.OpenAsync(new byte[] { 2 }, AnyCatalog.Accepted, 0, default);
        await first.CloseAsync(default);
        var reopened = await provider.OpenAsync(null, AnyCatalog.Accepted, 0, default);
        try
        {
            Assert.Equal(new byte[] { 2 }, reopened.Catalog.ToArray());
        }
        finally
        {
            await reopened.CloseAsync(default);
        }
    }
}
