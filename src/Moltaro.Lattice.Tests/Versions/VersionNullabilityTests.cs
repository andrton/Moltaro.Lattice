using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// Whether the version field is nullable changes nothing the database does with it: a nullable Int64
// field is a version and a replace given null conflicts, and a String version that is not nullable
// needs no value from an insert or an upsert, which ignore the version they are given.
public sealed class VersionNullabilityTests
{
    private static readonly LatticeSchema Schema = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Tally", "ClrType": "{{typeof(Tally).FullName}}", "Version": "Version",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Version", "Type": "Int64", "Nullable": true }
              ],
              "PrimaryKey": [1]
            },
            {
              "Id": 2, "Name": "Badge", "ClrType": "{{typeof(Badge).FullName}}", "Version": "Stamp",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "String" },
                { "Id": 2, "Name": "Name", "Type": "String" },
                { "Id": 3, "Name": "Stamp", "Type": "String" }
              ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);

    [Fact]
    public void Nullable_Int64_field_and_String_field_that_is_not_nullable_are_versions()
    {
        Assert.True(Schema.TryGetEntityType("Tally", out var tally));
        Assert.True(Schema.TryGetEntityType("Badge", out var badge));

        Assert.Equal("Version", tally.Version?.Name);
        Assert.True(tally.Version?.Declaration.IsNullable);
        Assert.Equal("Stamp", badge.Version?.Name);
        Assert.False(badge.Version?.Declaration.IsNullable);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Replace_with_a_null_nullable_Int64_version_conflicts_through_a_class_and_by_name()
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema);
        var tallies = database.Set<Tally>();
        var records = database.Set("Tally");
        await tallies.InsertAsync(new Tally { Id = 1, Name = "cash" });
        var record = new LatticeRecord(records.EntityType) { ["Id"] = 1L, ["Name"] = "unset", ["Version"] = null };

        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => tallies.ReplaceAsync(new Tally { Id = 1, Name = "unset", Version = null }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => records.ReplaceAsync(record));

        var current = tallies.Get(1L)!;
        Assert.Equal("cash", current.Name);
        Assert.NotNull(current.Version);
        Assert.NotEqual(0L, current.Version);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Insert_and_upsert_without_a_value_for_a_String_version_that_is_not_nullable_succeed()
    {
        await using var database = await TestDatabases.OpenMasterAsync(Schema);
        var badges = database.Set<Badge>();
        var records = database.Set("Badge");

        await badges.InsertAsync(new Badge { Id = "inserted", Name = "given null", Stamp = null! });
        await records.InsertAsync(new LatticeRecord(records.EntityType) { ["Id"] = "inserted by name", ["Name"] = "without the field" });
        await badges.UpsertAsync(new Badge { Id = "upserted", Name = "given null", Stamp = null! });
        await records.UpsertAsync(new LatticeRecord(records.EntityType) { ["Id"] = "upserted by name", ["Name"] = "without the field" });

        foreach (var id in new[] { "inserted", "inserted by name", "upserted", "upserted by name" })
        {
            Assert.True(LatticeRevision.TryParse(badges.Get(id)!.Stamp, out _));
        }
    }
}
