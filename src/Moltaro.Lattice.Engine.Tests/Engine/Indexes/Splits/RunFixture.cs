using System.Globalization;
using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// The entities of SplitSchema at the scale of a test, made as the reference fixture makes its users and
// groups (FixtureRecords of the measurement program): members whose logins ascend with their identities,
// each in one of 16 regions chosen at random by a generator of seed 42; teams named in the order of their
// identities; and the rename of the write trace, a team to its name in capitals, which sorts before every
// name in small letters, or back. Each change is a single write, as the fixture is loaded and the trace
// written one root at a time.
internal static class RunFixture
{
    public static async Task InsertMembersAsync(EngineDatabase database, int count)
    {
        var members = database.Set("Member");
        var random = new Random(42);

        for (var id = 1L; id <= count; id++)
        {
            var region = "region-" + (random.Next(16) + 1).ToString("D2", CultureInfo.InvariantCulture);

            await members.InsertAsync(new LatticeRecord(members.EntityType) { ["Id"] = id, ["Login"] = LoginOf(id), ["Region"] = region });
        }
    }

    public static async Task InsertTeamsAsync(EngineDatabase database, int count)
    {
        var teams = database.Set("Team");

        for (var id = 1L; id <= count; id++)
        {
            await teams.InsertAsync(new LatticeRecord(teams.EntityType) { ["Id"] = id, ["Name"] = TeamName(id, capitals: false) });
        }
    }

    public static async Task<LatticeWriteResult> RenameTeamAsync(EngineDatabase database, long id, bool capitals)
    {
        var teams = database.Set("Team");

        return await teams.ReplaceAsync(new LatticeRecord(teams.EntityType) { ["Id"] = id, ["Name"] = TeamName(id, capitals) });
    }

    public static string LoginOf(long id) => "user-" + id.ToString("D8", CultureInfo.InvariantCulture);

    public static string TeamName(long id, bool capitals) => (capitals ? "TEAM-" : "team-") + id.ToString("D5", CultureInfo.InvariantCulture);

    // The identity of the team a search of ByName finds under the name given, none or several failing.
    public static long TeamOf(EngineDatabase database, string name) =>
        (long)Assert.Single(database.Set("Team").Index("ByName").Find(IndexKey.Equal(name)))["Id"]!;
}
