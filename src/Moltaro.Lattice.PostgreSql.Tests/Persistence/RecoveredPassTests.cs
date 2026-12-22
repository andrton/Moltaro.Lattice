using Moltaro.Lattice.TestSupport.Enumeration;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

public sealed class RecoveredPassTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact(Skip = InsertedAfterTheStart.Returned)]
    public Task Pass_of_a_master_reopened_from_PostgreSQL_beside_inserts_returns_exactly_the_recovered_entities() =>
        RecoveredPass.BesideInsertsAsync(database.Provider("recovered_pass"));
}
