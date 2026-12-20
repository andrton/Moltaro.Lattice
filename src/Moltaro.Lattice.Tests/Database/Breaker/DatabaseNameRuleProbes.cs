using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Tests.Database.Breaker;

// Probe of the breaker against breaker target 2 of docs/work/epic-1/sprints/s33h.md: Validate refuses every name
// outside the rule of LatticeDatabaseOptions.DatabaseName and accepts every name within it, on every role, for
// every character as the first and as a later one, and at every length up to beyond the limit.
public sealed class DatabaseNameRuleProbes
{
    public static TheoryData<string> Roles => ["a MemoryOnly master", "a Durable master", "a child"];

    [Theory]
    [MemberData(nameof(Roles))]
    public void Validate_accepts_exactly_the_names_within_the_rule_for_every_character_in_every_place(string role)
    {
        var wrong = new List<string>();

        for (var code = 0; code <= char.MaxValue; code++)
        {
            var character = (char)code;

            foreach (var name in new[] { character.ToString(), "a" + character, "a" + character + "b", new string('a', 62) + character })
            {
                if (Accepted(role, name) != DatabaseNames.InTheRule(name))
                {
                    wrong.Add($"U+{code:X4} in a name of {name.Length}");
                }
            }
        }

        for (var length = 0; length <= 300; length++)
        {
            var name = new string('a', length);
            if (Accepted(role, name) != DatabaseNames.InTheRule(name))
            {
                wrong.Add($"a name of {length} letters");
            }
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong.Take(50)));
    }

    private static bool Accepted(string role, string name)
    {
        try
        {
            Options(role, name).Validate();
            return true;
        }
        catch (LatticeException error) when (error.Error == LatticeErrorEnum.InvalidConfiguration)
        {
            Assert.Contains(nameof(LatticeDatabaseOptions.DatabaseName), error.Message, StringComparison.Ordinal);
            return false;
        }
    }

    private static LatticeDatabaseOptions Options(string role, string databaseName) => role switch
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
        _ => new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = new Uri("lattice://127.0.0.1:7400"),
        },
    };
}
