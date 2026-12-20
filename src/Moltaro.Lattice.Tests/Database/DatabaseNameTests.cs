using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Tests.Database;

// The rule of LatticeDatabaseOptions.DatabaseName: one to 63 characters, each a lowercase ASCII letter, a
// digit, '-' or '_', the first a letter, taken as it is given. Validate refuses a missing name and every name
// outside the rule with InvalidConfiguration on every role, so that nothing opens with it.
public sealed class DatabaseNameTests
{
    private static readonly Uri Master = new("lattice://127.0.0.1:7400");

    public static TheoryData<string> Roles => ["a MemoryOnly master", "a Durable master", "a child"];

    public static MatrixTheoryData<string, string> NamesWithinTheRule =>
        new(["a MemoryOnly master", "a child"], ["o", OfLength(62), OfLength(63), "a-b_9"]);

    public static MatrixTheoryData<string, string> NamesOutsideTheRule =>
        new(["a MemoryOnly master", "a child"], [
            OfLength(64),
            "9orders",
            "-orders",
            "_orders",
            "Orders",
            "orDers",
            "orderS",
            " orders",
            "orders ",
            "ordérs",
            "orders.eu",
        ]);

    [Theory]
    [MemberData(nameof(Roles))]
    public void Options_without_a_DatabaseName_are_refused_on_every_role(string role) =>
        ExpectRefused(Options(role, databaseName: null));

    [Theory]
    [MemberData(nameof(Roles))]
    public void An_empty_DatabaseName_is_refused_on_every_role(string role) =>
        ExpectRefused(Options(role, databaseName: ""));

    [Theory]
    [MemberData(nameof(NamesWithinTheRule))]
    public void A_name_within_the_rule_is_accepted_on_a_master_and_a_child(string role, string databaseName) =>
        Options(role, databaseName).Validate();

    [Theory]
    [MemberData(nameof(NamesOutsideTheRule))]
    public void A_name_outside_the_rule_is_refused_on_a_master_and_a_child_and_never_trimmed_or_folded(string role, string databaseName) =>
        ExpectRefused(Options(role, databaseName));

    // A name of the length given: a letter, then digits.
    private static string OfLength(int length) => "o" + string.Concat(Enumerable.Range(1, length - 1).Select(index => index % 10));

    private static LatticeDatabaseOptions Options(string role, string? databaseName) => role switch
    {
        "a MemoryOnly master" => new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = TestData.Schema,
        },
        "a Durable master" => new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            PersistenceProvider = new UnusedPersistenceProvider(),
        },
        "a child" => new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = Master,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "No such role."),
    };

    private static void ExpectRefused(LatticeDatabaseOptions options)
    {
        var error = Assert.Throws<LatticeException>(options.Validate);

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, error.Error);
        Assert.Contains(nameof(LatticeDatabaseOptions.DatabaseName), error.Message, StringComparison.Ordinal);
    }
}
