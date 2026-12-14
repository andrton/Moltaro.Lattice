using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

public sealed class DurableOpeningTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public Task A_new_store_needs_a_schema_and_reopens_without_one_at_the_same_position() =>
        DurableOpening.CreateAndReopenAsync(database.Provider("create"));

    [PostgreSqlFact]
    public Task A_different_layout_name_or_version_is_refused_without_changing_the_catalog() =>
        DurableOpening.DifferentSchemaAsync(database.Provider("different"));

    [PostgreSqlFact]
    public Task A_second_master_cannot_take_over_until_the_first_closes() =>
        DurableOpening.SecondMasterAsync(database.Provider("occupied"), "occupied");

    [PostgreSqlFact]
    public async Task An_unreachable_or_silent_server_fails_within_the_open_budget()
    {
        using var closed = new ClosedPort();
        await DurableOpening.UnreachableAsync(PostgreSqlDatabase.At(closed.Address));
        using var silent = new ListeningPort();
        await DurableOpening.UnreachableAsync(PostgreSqlDatabase.At(silent.Address));
    }
}
