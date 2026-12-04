using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate.Workload;

// The read mix of the reference fixture (docs/design/milestone-1-engine-contract.md, "Reproducible first
// fixture"): 80% reads by identifier, of which a fixed 5% name a missing key, 15% exact lookups of a
// declared index and 5% leading-key or range lookups with Limit 20; the type mix 80% User, 10% Setting, 5%
// Group and 5% Role. ReadMix makes every proportion exact in each block of 2,000 reads, so the tests count
// whole blocks. Whether a key or a value is the fixture's is decided by the fixture's own records
// (FixtureValues), not by the generator of the reads.
public sealed class ReadMixTests
{
    private const int Blocks = 10;

    // The type mix within one class of a block: the entity type and its share in percent.
    private static readonly (string EntityType, int Percent)[] TypeMix = [("User", 80), ("Setting", 10), ("Group", 5), ("Role", 5)];

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Every_block_of_the_mix_holds_80_percent_reads_by_identifier_15_percent_exact_lookups_and_5_percent_ranges()
    {
        foreach (var block in BlocksOf(GateHarness.Seed))
        {
            Assert.Equal(1_600, block.Count(read => read.Class == ReadClassEnum.Identifier));
            Assert.Equal(300, block.Count(read => read.Class == ReadClassEnum.ExactIndex));
            Assert.Equal(100, block.Count(read => read.Class == ReadClassEnum.Range));
            Assert.DoesNotContain(block, read => read.Class == ReadClassEnum.View);
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void A_fixed_5_percent_of_the_reads_by_identifier_name_a_key_the_fixture_does_not_have()
    {
        var fixture = FixtureValues.Of;

        foreach (var block in BlocksOf(GateHarness.Seed))
        {
            var identifiers = block.Where(read => read.Class == ReadClassEnum.Identifier).ToList();

            Assert.Equal(80, identifiers.Count(read => read.Missing));
            Assert.DoesNotContain(block, read => read.Missing && read.Class != ReadClassEnum.Identifier);

            foreach (var read in identifiers)
            {
                Assert.True(FixtureValues.IsKeyOf(read.EntityType, read.Identifier), $"{read} names no key of the type of {read.EntityType}.");
                Assert.True(fixture.HasKey(read.EntityType, read.Identifier) != read.Missing, $"{read} says Missing {read.Missing}, but the fixture says otherwise.");
            }
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Every_class_addresses_80_percent_users_10_percent_settings_5_percent_groups_and_5_percent_roles()
    {
        foreach (var block in BlocksOf(GateHarness.Seed))
        {
            foreach (var (readClass, count) in new[] { (ReadClassEnum.Identifier, 1_600), (ReadClassEnum.ExactIndex, 300), (ReadClassEnum.Range, 100) })
            {
                foreach (var (entityType, percent) in TypeMix)
                {
                    Assert.Equal(count * percent / 100, block.Count(read => read.Class == readClass && read.EntityType == entityType));
                }
            }

            // The missing keys follow the type mix as well, so that no type is read only where it exists.
            foreach (var (entityType, percent) in TypeMix)
            {
                Assert.Equal(80 * percent / 100, block.Count(read => read.Missing && read.EntityType == entityType));
            }
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void An_exact_lookup_names_every_field_of_a_declared_index_with_values_the_fixture_holds()
    {
        var fixture = FixtureValues.Of;

        foreach (var block in BlocksOf(GateHarness.Seed))
        {
            var exact = block.Where(read => read.Class == ReadClassEnum.ExactIndex).ToList();

            foreach (var read in exact)
            {
                Assert.Null(read.Identifier);
                Assert.Null(read.From);
                Assert.Null(read.Limit);
                Assert.NotNull(read.First);

                var holds = (read.EntityType, read.Index) switch
                {
                    ("User", "ByLogin") => read.Second is null && fixture.Logins.Contains(read.First),
                    ("User", "ByEmail") => read.Second is null && fixture.Emails.Contains(read.First),
                    ("Group", "ByName") => read.Second is null && fixture.GroupNames.Contains(read.First),
                    ("Role", "ByName") => read.Second is null && fixture.RoleNames.Contains(read.First),
                    ("Setting", "BySectionAndName") => read.Second is not null && fixture.SectionNames.Contains((read.First, read.Second)),
                    _ => false,
                };

                Assert.True(holds, $"{read} is not an exact lookup of a declared index with values of the fixture.");
            }

            // The lookups of users go to the unique index of Login and to the non-unique one of Email, half each.
            Assert.Equal(120, exact.Count(read => read.Index == "ByLogin"));
            Assert.Equal(120, exact.Count(read => read.Index == "ByEmail"));
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void A_range_read_has_Limit_20_and_starts_at_a_leading_key_or_a_bound_the_fixture_holds()
    {
        var fixture = FixtureValues.Of;

        foreach (var block in BlocksOf(GateHarness.Seed))
        {
            foreach (var read in block.Where(read => read.Class == ReadClassEnum.Range))
            {
                Assert.Equal(20, read.Limit);
                Assert.Null(read.Identifier);
                Assert.Null(read.Second);

                var holds = (read.EntityType, read.Index) switch
                {
                    ("User", "ByRegionAndLogin") => read.First is not null && read.From is not null && fixture.RegionLogins.Contains((read.First, read.From)),
                    ("Setting", "BySectionAndName") => read.First is not null && read.From is null && fixture.Sections.Contains(read.First),
                    ("Group", "ByName") => read.First is null && read.From is not null && fixture.GroupNames.Contains(read.From),
                    ("Role", "ByName") => read.First is null && read.From is not null && fixture.RoleNames.Contains(read.From),
                    _ => false,
                };

                Assert.True(holds, $"{read} is not a range read of the index its type uses, from values of the fixture.");
            }
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_same_seed_gives_the_same_mix_and_another_seed_another()
    {
        var first = ReadMix.Generate(GateHarness.Seed).Take(ReadMix.BlockLength).ToList();
        var again = ReadMix.Generate(GateHarness.Seed).Take(ReadMix.BlockLength).ToList();
        var other = ReadMix.Generate(GateHarness.Seed + 1).Take(ReadMix.BlockLength).ToList();

        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_stream_of_views_reads_users_that_exist_the_same_for_the_same_seed()
    {
        var fixture = FixtureValues.Of;
        var views = ReadMix.Views(GateHarness.Seed).Take(1_000).ToList();

        Assert.All(views, read =>
        {
            Assert.Equal(ReadClassEnum.View, read.Class);
            Assert.Equal("User", read.EntityType);
            Assert.False(read.Missing);
            Assert.True(fixture.HasKey("User", read.Identifier), $"{read} names no user of the fixture.");
        });

        Assert.Equal(views, ReadMix.Views(GateHarness.Seed).Take(1_000));
        Assert.True(views.Select(read => read.Identifier).Distinct().Count() > 900, "The views read nearly the same users over and over.");
    }

    // The first blocks of the mix of the seed, each as a list of its reads.
    private static List<List<ReadRequest>> BlocksOf(ulong seed) =>
        [.. ReadMix.Generate(seed).Take(Blocks * ReadMix.BlockLength).Chunk(ReadMix.BlockLength).Select(block => block.ToList())];
}
