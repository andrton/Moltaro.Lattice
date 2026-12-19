using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening;

// The name of a Durable store on the test provider (DurableNaming), and where a refused open ends: inside the
// engine's check of the stored catalog, before the provider gives a session (CheckedOpens).
public sealed class DurableNameTests
{
    public static TheoryData<string> StoredNames => [TestOptions.DatabaseName, DatabaseNames.Longest('a')];

    public static TheoryData<string, string, bool> OtherNames => new()
    {
        { TestOptions.DatabaseName, DatabaseNames.Other, true },
        { TestOptions.DatabaseName, DatabaseNames.Other, false },
        { TestOptions.DatabaseName, TestOptions.DatabaseName + "2", true },
        { TestOptions.DatabaseName, TestOptions.DatabaseName + "2", false },
        { DatabaseNames.Longest('a'), DatabaseNames.Longest('b'), true },
        { DatabaseNames.Longest('a'), DatabaseNames.Longest('b'), false },
    };

    private static LatticeSchema OtherSchema { get; } = LatticeSchema.Compile("""
        { "EntityTypes": [ { "Id": 1, "Name": "Note", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" } ], "PrimaryKey": [1] } ] }
        """);

    [Theory]
    [MemberData(nameof(StoredNames))]
    public Task A_store_reopened_under_the_name_it_was_created_with_opens_with_its_data(string databaseName) =>
        DurableNaming.SameNameAsync(new ControlledProvider(), databaseName);

    [Fact(Skip = NotBuiltYet.Reason)]
    public Task A_name_of_63_characters_of_every_kind_crosses_the_catalog_unchanged() =>
        DurableNaming.NameRoundTripAsync(new ControlledProvider(), DatabaseNames.LongestOfEveryKind);

    [Theory(Skip = NotBuiltYet.Reason)]
    [MemberData(nameof(OtherNames))]
    public Task A_store_opened_under_another_name_is_refused_naming_both_and_is_left_as_it_was(string stored, string opening, bool withSchema) =>
        DurableNaming.OtherNameAsync(new ControlledProvider(), stored, opening, withSchema);

    [Fact(Skip = NotBuiltYet.Reason)]
    public Task A_store_opened_under_another_name_with_another_schema_is_refused_for_its_name() =>
        DurableNaming.OtherNameAndSchemaAsync(new ControlledProvider());

    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData("a name of length zero")]
    [InlineData("a name that breaks the rule")]
    [InlineData("a name that starts with a digit")]
    [InlineData("a length of 64")]
    [InlineData("a byte after the name that is not zero")]
    public Task A_catalog_whose_name_field_is_outside_the_rule_is_refused_as_an_unreadable_catalog(string field) =>
        DurableNaming.NameFieldOutsideTheRuleAsync(_ => new ControlledProvider(), field);

    // The test provider has no leadership number to show that a running master keeps leading; it shows where the
    // refusal ends the open.
    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData("another name")]
    [InlineData("another schema")]
    public async Task A_refused_open_ends_inside_the_check_of_the_catalog_before_the_provider_gives_a_session(string refusal)
    {
        var store = new ControlledProvider();
        await using (await LatticeDatabase.OpenAsync(Options(store, TestOptions.DatabaseName, PieceSchema.Schema)))
        {
        }

        var provider = new CheckedOpens(store);
        var options = refusal == "another name"
            ? Options(provider, DatabaseNames.Other, PieceSchema.Schema)
            : Options(provider, TestOptions.DatabaseName, OtherSchema);

        var failure = await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(options).AsTask());

        Assert.Equal(refusal == "another name" ? LatticeErrorEnum.InvalidConfiguration : LatticeErrorEnum.InvalidSchema, failure.Error);
        Assert.Same(failure, Assert.Single(provider.Refusals));
        Assert.Equal(0, provider.Sessions);
    }

    private static LatticeDatabaseOptions Options(ILatticePersistenceProvider provider, string databaseName, LatticeSchema schema) => new()
    {
        DatabaseName = databaseName,
        PersistenceProvider = provider,
        Schema = schema,
        OpenTimeout = Bound,
    };
}
