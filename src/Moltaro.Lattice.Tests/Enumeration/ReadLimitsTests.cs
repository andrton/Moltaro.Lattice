using Moltaro.Lattice.TestSupport.Enumeration;

namespace Moltaro.Lattice.Tests.Enumeration;

// The read limits of the options of a database (LatticeDatabaseOptions.ReadMemoryLimit and
// ReadTimeLimit), apart from what each limit counts (ReadMemoryLimitTests, ReadTimeLimitTests). The
// limits of a read are options of the database only: no read takes a limit of its own. That Validate
// refuses a limit that is set and not positive is stated by LatticeDatabaseOptionsTests:
// - Without a limit an enumeration of any length runs to its end, also under limits as large as their
//   types allow, from which a deadline has to be computed without overflow.
public sealed class ReadLimitsTests
{
    [Fact]
    public async Task Enumeration_without_a_read_limit_runs_to_its_end()
    {
        const int Count = 10_000;
        const int LongTags = 1_000;

        // No limit, and the largest limits the types allow.
        await using var unlimited = await TestDatabases.OpenMasterAsync();
        await using var largest = await TestDatabases.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = TestData.Schema,
            ReadMemoryLimit = long.MaxValue,
            ReadTimeLimit = TimeSpan.MaxValue,
        });

        foreach (var database in new[] { unlimited, largest })
        {
            var users = database.Set<User>();
            var tags = database.Set<Tag>();

            for (var id = 1L; id <= Count; id++)
            {
                await users.InsertAsync(new User { Id = id, Name = $"user {id}" });
            }

            // Keys whose text the pass remembers: a thousand of a thousand characters each.
            for (var tag = 0; tag < LongTags; tag++)
            {
                await tags.InsertAsync(new Tag { Name = $"{tag:D4}".PadRight(1_000, 't'), Color = "red" });
            }

            foreach (var form in EnumerationForms.All)
            {
                var returned = await UserPass.Of(database, form).ToListAsync();

                Assert.Equal(Enumerable.Range(1, Count).Select(id => (long)id), returned.Select(item => item.Id).Order());
                Assert.All(returned, item => Assert.Equal($"user {item.Id}", item.Name));
            }

            Assert.Equal(LongTags, tags.Enumerate().Select(tag => tag.Name).Distinct().Count());
            Assert.Equal(LongTags, database.Set("Tag").Enumerate().Count());
        }
    }
}
