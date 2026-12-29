using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// PostgreSQL also warns of what says nothing against the commit, as near a wraparound of the transaction IDs, when it does so at
// every commit. The warning of a function has the same code, 01000, as that of a wait for a standby that was given up, and
// a deferred trigger raises it where that one comes, at the COMMIT.
public sealed class OtherWarningTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task A_commit_during_which_PostgreSQL_warns_of_something_else_is_confirmed_and_its_connection_stays()
    {
        const string Store = "other_warning";
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await ProviderWrites.InSessionAsync(database.Provider(Store), async (session, token) =>
        {
            await using var warn = new NpgsqlCommand($"""
                CREATE TABLE public.warned (sequence numeric);
                CREATE FUNCTION public.warn() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    INSERT INTO public.warned VALUES (NEW.sequence);
                    RAISE WARNING 'something else';
                    RETURN NULL;
                END $$;
                CREATE CONSTRAINT TRIGGER warn AFTER UPDATE ON {Store}.control
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.warn()
                """, connection);
            await warn.ExecuteNonQueryAsync(token);
            var leader = await database.LeadershipBackendAsync(Store);

            for (byte write = 1; write <= 2; write++)
            {
                Assert.Equal((ulong)write, await session.CommitAsync(write - 1UL, write, new[] { write },
                    new[] { ProviderWrites.Success(ProviderWrites.Admission(write)) }, ProgressReports.Ignored, token));
            }

            Assert.Equal(leader, await database.LeadershipBackendAsync(Store));
            await using var warned = new NpgsqlCommand("SELECT count(*) FROM public.warned", connection);
            Assert.Equal(2L, await warned.ExecuteScalarAsync(token));
        }, create: true);
    }
}
