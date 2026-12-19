using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

// The name of a Durable store on PostgreSQL (DurableNaming), each scenario on stores of its own in the database of
// the class, and two stores of two names in two PostgreSQL schemas of one database.
public sealed class DurableNamingTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    public static TheoryData<string, string> StoredNames => new()
    {
        { "same_name", TestOptions.DatabaseName },
        { "same_longest", DatabaseNames.Longest('a') },
    };

    public static TheoryData<string, string, string, bool> OtherNames => new()
    {
        { "other_with_schema", TestOptions.DatabaseName, DatabaseNames.Other, true },
        { "other_without_schema", TestOptions.DatabaseName, DatabaseNames.Other, false },
        { "longer_with_schema", TestOptions.DatabaseName, TestOptions.DatabaseName + "2", true },
        { "longer_without_schema", TestOptions.DatabaseName, TestOptions.DatabaseName + "2", false },
        { "last_with_schema", DatabaseNames.Longest('a'), DatabaseNames.Longest('b'), true },
        { "last_without_schema", DatabaseNames.Longest('a'), DatabaseNames.Longest('b'), false },
    };

    public static TheoryData<string, string> FieldsOutsideTheRule => new()
    {
        { "length_zero", "a name of length zero" },
        { "breaks_rule", "a name that breaks the rule" },
        { "digit_first", "a name that starts with a digit" },
        { "length_64", "a length of 64" },
        { "byte_after", "a byte after the name that is not zero" },
    };

    [PostgreSqlTheory]
    [MemberData(nameof(StoredNames))]
    public Task A_store_reopened_under_the_name_it_was_created_with_opens_with_its_data(string store, string databaseName) =>
        DurableNaming.SameNameAsync(database.Provider(store), databaseName);

    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public Task A_name_of_63_characters_of_every_kind_crosses_the_catalog_unchanged() =>
        DurableNaming.NameRoundTripAsync(database.Provider("every_kind"), DatabaseNames.LongestOfEveryKind);

    [PostgreSqlTheory(Skip = NotBuiltYet.Reason)]
    [MemberData(nameof(OtherNames))]
    public Task A_store_opened_under_another_name_is_refused_naming_both_and_is_left_as_it_was(string store, string stored, string opening, bool withSchema) =>
        DurableNaming.OtherNameAsync(database.Provider(store), stored, opening, withSchema);

    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public Task A_store_opened_under_another_name_with_another_schema_is_refused_for_its_name() =>
        DurableNaming.OtherNameAndSchemaAsync(database.Provider("other_name_and_schema"));

    [PostgreSqlTheory(Skip = NotBuiltYet.Reason)]
    [MemberData(nameof(FieldsOutsideTheRule))]
    public Task A_catalog_whose_name_field_is_outside_the_rule_is_refused_as_an_unreadable_catalog(string store, string field) =>
        DurableNaming.NameFieldOutsideTheRuleAsync(part => database.Provider($"{store}_{part}"), field);

    [PostgreSqlTheory(Skip = NotBuiltYet.Reason)]
    [InlineData("orders_with_schema", "billing_with_schema", true)]
    [InlineData("orders_without_schema", "billing_without_schema", false)]
    public async Task A_master_given_the_PostgreSQL_schema_of_another_database_beside_its_own_is_refused(string orders, string billing, bool withSchema)
    {
        await DurableNaming.SameNameAsync(database.Provider(orders), TestOptions.DatabaseName);

        await DurableNaming.OtherNameAsync(database.Provider(billing), DatabaseNames.Other, TestOptions.DatabaseName, withSchema);
    }
}
