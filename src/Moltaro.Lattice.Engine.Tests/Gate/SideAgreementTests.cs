using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// The engine and both variants of the optimized managed reference hold identical logical states at the
// points where the memory gate compares them, after load and after the churn trace, and that state is the
// fixture's: the digest of every record of every side equals the digest of the generated fixture. They
// give the same answers to a seeded sample of every read class, missing keys and the Limit of 20
// included, at both points, so the reference keeps every declared index current through the churn. And
// the same calls of the write trace leave the three in one state. These tests state correctness only;
// what any side holds in bytes is never asserted.
public sealed class SideAgreementTests(LoadedSides sides) : IClassFixture<LoadedSides>
{
    [Fact(Skip = GateHarness.NotBuilt)]
    public async Task After_load_the_engine_and_both_variants_of_the_reference_hold_exactly_the_fixture()
    {
        var states = await sides.States;

        Assert.Equal(["engine", "String", "Utf8"], states.Names);
        Assert.All(states.AfterLoad.Digests, digest => Assert.Equal(FixtureDigest(), digest));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public async Task After_the_churn_trace_the_engine_and_both_variants_of_the_reference_hold_exactly_the_fixture_again()
    {
        var states = await sides.States;

        Assert.All(states.AfterChurn.Digests, digest => Assert.Equal(FixtureDigest(), digest));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public async Task For_a_seeded_sample_of_every_read_class_every_side_gives_the_same_answers_after_load_and_after_the_churn()
    {
        var states = await sides.States;

        foreach (var readClass in Enum.GetValues<ReadClassEnum>())
        {
            Assert.Contains(states.Requests, read => read.Class == readClass);
        }

        foreach (var point in new[] { states.AfterLoad, states.AfterChurn })
        {
            for (var index = 0; index < states.Requests.Count; index++)
            {
                var engine = point.Answers[0][index];

                for (var side = 1; side < states.Names.Count; side++)
                {
                    Assert.True(engine == point.Answers[side][index],
                        $"{states.Names[side]} answers {states.Requests[index]} with {point.Answers[side][index]}, the engine with {engine}.");
                }
            }
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public async Task A_read_by_identifier_or_through_a_view_finds_its_entity_and_a_missing_key_nothing_on_every_side()
    {
        var states = await sides.States;

        foreach (var (read, answers) in Answered(states, ReadClassEnum.Identifier, ReadClassEnum.View))
        {
            Assert.All(answers, answer => Assert.Equal(read.Missing ? 0 : 1, answer.Count));
        }

        Assert.Contains(states.Requests, read => read.Missing);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public async Task An_exact_lookup_finds_the_one_root_of_the_fixture_that_holds_its_values_on_every_side()
    {
        var states = await sides.States;

        // Every value of these indexes, a pair for the compound one, is held by one root of the fixture.
        foreach (var (_, answers) in Answered(states, ReadClassEnum.ExactIndex))
        {
            Assert.All(answers, answer => Assert.Equal(1, answer.Count));
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public async Task A_range_read_returns_its_first_20_matches_or_all_of_them_when_fewer_match_on_every_side()
    {
        var states = await sides.States;
        var fewer = 0;

        foreach (var (read, answers) in Answered(states, ReadClassEnum.Range))
        {
            var matches = Matches(read);
            fewer += matches < 20 ? 1 : 0;

            Assert.All(answers, answer => Assert.Equal(Math.Min(20, matches), answer.Count));
        }

        Assert.True(fewer >= 3, "The sample holds no range read with fewer than 20 matches.");
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public async Task The_same_calls_of_the_write_trace_leave_every_side_in_one_state()
    {
        var states = await sides.States;
        var digests = states.AfterWrites.Digests;

        Assert.Equal(states.Names.Count, digests.Count);
        Assert.All(digests, digest => Assert.Equal(digests[0], digest));
        Assert.NotEqual(FixtureDigest(), digests[0]);
    }

    private static string FixtureDigest() => ReferenceFixture.Digest(GeneratedRecords.Of(FixtureForms.Full).Records);

    // The reads of the classes given with the answers of every side at both points.
    private static IEnumerable<(ReadRequest Read, IEnumerable<ReadAnswer> Answers)> Answered(SideStates states, params ReadClassEnum[] classes)
    {
        for (var index = 0; index < states.Requests.Count; index++)
        {
            var read = states.Requests[index];

            if (classes.Contains(read.Class))
            {
                yield return (read, new[] { states.AfterLoad, states.AfterChurn }.SelectMany(point => point.Answers.Select(answers => answers[index])));
            }
        }
    }

    // How many roots of the fixture the range read matches without its Limit, counted from the generated
    // records by an ordinal comparison of the indexed text.
    private static int Matches(ReadRequest read)
    {
        var records = GeneratedRecords.Of(FixtureForms.Full, read.EntityType);

        return (read.EntityType, read.Index) switch
        {
            ("User", "ByRegionAndLogin") => records.Count(user => Is(user, "Region", read.First!) && AtLeast(user, "Login", read.From!)),
            ("Setting", "BySectionAndName") => records.Count(setting => Is(setting, "Section", read.First!)),
            ("Group", "ByName") or ("Role", "ByName") => records.Count(record => AtLeast(record, "Name", read.From!)),
            _ => throw new ArgumentException($"{read} is no range read of the mix."),
        };
    }

    private static bool Is(LatticeRecord record, string field, string value) => string.Equals((string)record[field]!, value, StringComparison.Ordinal);

    private static bool AtLeast(LatticeRecord record, string field, string bound) => string.CompareOrdinal((string)record[field]!, bound) >= 0;
}
