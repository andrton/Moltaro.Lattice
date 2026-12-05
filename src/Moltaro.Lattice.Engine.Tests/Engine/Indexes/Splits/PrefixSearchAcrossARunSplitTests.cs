using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// A search by fewer parts than its index stands before a separator under the edge identity, which a split
// at the insert point between two keys writes, so it finds the entries of its parts left of it as well
// (docs/design/ordered-index.md, "Writes"). The members of RunFixture load Member.ByRegionAndLogin as 16
// interleaved runs; its leaves are full after the load, which only splits at the insert point make, and each
// of those splits is between two keys, since every login is distinct. A search by Region alone returns every
// login of the region in order, forwards, in reverse, and in pages of Offset and Limit both ways, on the
// master and on a child loaded from it.
public sealed class PrefixSearchAcrossARunSplitTests
{
    private const int Members = 16_000;

    private const int Regions = 16;

    private const int Page = 97;

    [Fact]
    public async Task A_search_by_the_first_part_of_an_index_loaded_as_runs_returns_every_entry_of_that_part_in_both_directions_and_in_pages()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(SplitSchema.Schema);

        await RunFixture.InsertMembersAsync(master, Members);

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

        await child.WaitForPositionAsync(master.Position, Bound);

        var expected = LoginsByRegion();

        foreach (var database in new[] { master, child })
        {
            Assert.True(RunSplit.FillOf(database, "Member", "ByRegionAndLogin") >= 0.9, "ByRegionAndLogin was not filled by splits at the insert point.");

            var byRegionAndLogin = database.Set("Member").Index("ByRegionAndLogin");

            foreach (var (region, logins) in expected)
            {
                var key = IndexKey.Equal(region);
                var forwards = await byRegionAndLogin.FindAsync(key, new LatticeFindOptions());
                var backwards = await byRegionAndLogin.FindAsync(key, new LatticeFindOptions { Reverse = true });

                Assert.Equal(logins, forwards.Items.Select(LoginOf));
                Assert.Equal(logins.AsEnumerable().Reverse(), backwards.Items.Select(LoginOf));
                Assert.Equal(logins, await PagesAsync(byRegionAndLogin, key, reverse: false));
                Assert.Equal(logins.AsEnumerable().Reverse(), await PagesAsync(byRegionAndLogin, key, reverse: true));
            }
        }
    }

    // The logins of each region in the order of the index, as RunFixture chooses the regions.
    private static SortedDictionary<string, List<string>> LoginsByRegion()
    {
        var random = new Random(42);
        var regions = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);

        for (var id = 1L; id <= Members; id++)
        {
            var region = "region-" + (random.Next(Regions) + 1).ToString("D2", CultureInfo.InvariantCulture);

            if (!regions.TryGetValue(region, out var logins))
            {
                logins = [];
                regions.Add(region, logins);
            }

            logins.Add(RunFixture.LoginOf(id));
        }

        return regions;
    }

    // Every match of the key, read in pages of Offset and Limit.
    private static async Task<List<string>> PagesAsync(ILatticeIndex<LatticeRecord> index, IndexKey key, bool reverse)
    {
        var logins = new List<string>();

        for (var offset = 0; ; offset += Page)
        {
            var page = await index.FindAsync(key, new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = Page });

            logins.AddRange(page.Items.Select(LoginOf));

            if (!page.HasMore)
            {
                return logins;
            }
        }
    }

    private static string LoginOf(LatticeRecord member) => member.Get<string>("Login")!;
}
