using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence.Breaker;

public sealed class PassBesideDurableWritersProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public Task A_pass_of_a_master_reopened_from_PostgreSQL_beside_writers_that_never_pause_returns_each_stable_entity_once_and_no_later_insert() =>
        PassBesideDurableWriters.RunAsync(database.Provider("pass_beside_writers"));
}
