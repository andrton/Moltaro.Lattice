using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// The engine and both variants of the optimized managed reference hold identical logical states at the
// points where the memory gate compares them, after load and after the churn trace, and that state is the
// fixture's: the digest of every record of every side equals the digest of the generated fixture. At every
// point of the gate, the moved state of the churn trace and the state after the write trace included, they
// give the same answers to a seeded sample of every read class, and each answer finds as many entities as
// a plain model of the fixture does, so a stale or a leaked index entry shows: at the moved state the moved
// values are found and the fixture's values find nothing. Probes of the comparers tell Ordinal text and
// compound keys compared by their parts from other comparers. At the points the gate compares, the engine
// is at rest and the native component of its footprint is what an independent counting allocator granted,
// and in both variants of the reference two roots that hold the same Dictionary value, or the same Plain
// value that repeats, hold it as one instance.
// These tests state correctness only; what a side holds in bytes is never asserted.
public sealed class SideAgreementTests(LoadedSides sides) : IClassFixture<LoadedSides>
{
    [Fact]
    public async Task After_load_the_engine_and_both_variants_of_the_reference_hold_exactly_the_fixture()
    {
        var states = await sides.States;

        Assert.Equal(["engine", "String", "Utf8"], states.Names);
        Assert.All(states.AfterLoad.Digests, digest => Assert.Equal(FixtureDigest(), digest));
    }

    [Fact]
    public async Task After_the_churn_trace_the_engine_and_both_variants_of_the_reference_hold_exactly_the_fixture_again()
    {
        var states = await sides.States;

        Assert.All(states.AfterChurn.Digests, digest => Assert.Equal(FixtureDigest(), digest));
    }

    [Fact]
    public async Task At_the_moved_state_and_after_the_write_trace_every_side_holds_one_state_other_than_the_fixture()
    {
        var states = await sides.States;

        foreach (var point in new[] { states.Moved, states.AfterWrites })
        {
            Assert.All(point.Digests, digest => Assert.Equal(point.Digests[0], digest));
            Assert.NotEqual(FixtureDigest(), point.Digests[0]);
        }
    }

    [Fact]
    public async Task At_every_point_every_side_gives_the_same_answers_to_a_seeded_sample_of_every_read_class()
    {
        var states = await sides.States;

        foreach (var readClass in Enum.GetValues<ReadClassEnum>())
        {
            Assert.Contains(states.AfterLoad.Requests, read => read.Class == readClass);
        }

        foreach (var point in states.Points)
        {
            for (var index = 0; index < point.Requests.Count; index++)
            {
                var engine = point.Answers[0][index];

                for (var side = 1; side < states.Names.Count; side++)
                {
                    Assert.True(engine == point.Answers[side][index],
                        $"{point.Name}: {states.Names[side]} answers {point.Requests[index]} with {point.Answers[side][index]}, the engine with {engine}.");
                }
            }
        }
    }

    [Fact]
    public async Task At_every_point_every_answer_finds_as_many_entities_as_the_model_of_the_fixture()
    {
        var states = await sides.States;
        var load = states.AfterLoad;

        // The sample holds missing keys, which find nothing, and range reads that reach their Limit of 20
        // and that find fewer, where fewer match.
        Assert.Contains(load.Requests, read => read.Missing);
        Assert.True(Ranges(load).Count(expected => expected < 20) >= 3, "The sample holds too few range reads with fewer than 20 matches.");
        Assert.True(Ranges(load).Any(expected => expected == 20), "The sample holds no range read that reaches its Limit.");

        foreach (var point in states.Points)
        {
            for (var index = 0; index < point.Requests.Count; index++)
            {
                for (var side = 0; side < states.Names.Count; side++)
                {
                    Assert.True(point.Expected[index] == point.Answers[side][index].Count,
                        $"{point.Name}: {states.Names[side]} finds {point.Answers[side][index].Count} for {point.Requests[index]}, the model {point.Expected[index]}.");
                }
            }
        }
    }

    [Fact]
    public async Task At_the_moved_state_every_side_finds_the_moved_values_and_nothing_at_the_values_of_the_fixture()
    {
        var states = await sides.States;
        var moved = states.Moved;
        var movedReads = 0;

        for (var index = 0; index < moved.Requests.Count; index++)
        {
            if (moved.Requests[index].Class != ReadClassEnum.ExactIndex)
            {
                continue;
            }

            // The reads of the mix name the fixture's values; the reads made for the point their moved forms.
            var found = index < moved.BaseCount ? 0 : 1;
            movedReads += found;

            Assert.All(moved.Answers, answers => Assert.Equal(found, answers[index].Count));
        }

        Assert.True(movedReads >= 1_000, "The moved state was read with too few moved values.");
    }

    [Fact]
    public async Task Text_compares_ordinally_and_a_compound_key_by_its_parts_in_order_on_every_side()
    {
        var states = await sides.States;
        var point = states.AfterLoad;
        var requests = point.Requests.ToList();
        var probes = ComparerProbes.All();

        foreach (var probe in probes)
        {
            var index = requests.IndexOf(probe);

            Assert.True(index >= 0, $"The probe {probe} was not read.");
            Assert.All(point.Answers, answers => Assert.Equal(point.Expected[index], answers[index].Count));
            Assert.All(point.Answers, answers => Assert.Equal(point.Answers[0][index], answers[index]));
        }

        // An uppercase login finds nothing; an uppercase bound starts before every lowercase name.
        Assert.Equal(0, point.Expected[requests.IndexOf(probes[0])]);
        Assert.Equal(20, point.Expected[requests.IndexOf(probes.First(probe => probe.From == "GROUP-09990"))]);
    }

    [Fact]
    public async Task At_the_points_the_gate_compares_the_native_component_of_the_engine_is_what_the_counting_allocator_granted()
    {
        var states = await sides.States;

        foreach (var rest in new[] { states.AfterLoad.Rest, states.AfterChurn.Rest })
        {
            Assert.NotNull(rest);
            Assert.True(rest.FootprintNativeBytes == rest.AllocatorHeldBytes, "The native component differs from what the counting allocator granted.");
            Assert.True(rest.AllocatorHeldBytes == rest.ArenaSegmentBytes, "The counting allocator and the arena count different segments.");
            Assert.True(rest.AllocatorHeldBytes == rest.BudgetGrantedBytes, "The counting allocator and the budget count different grants.");
            Assert.True(rest.AllocatorHeldBytes > 0, "The engine holds the fixture in no native memory.");
        }
    }

    [Fact]
    public async Task At_the_points_the_gate_compares_nothing_of_the_engine_is_retired_queued_or_pending_and_nothing_is_prepared_beyond_the_standing_reserve_of_the_indexes()
    {
        var states = await sides.States;

        foreach (var rest in new[] { states.AfterLoad.Rest, states.AfterChurn.Rest })
        {
            Assert.NotNull(rest);
            Assert.Equal(0, rest.RetiredBytes);
            // At rest the prepared bytes are the nodes the pools of the indexes keep as their standing
            // reserve (docs/design/ordered-index.md, "The standing reserve"), and no write is half-prepared.
            Assert.Equal(rest.ReservedNodeBytes, rest.PreparedBytes);
            Assert.Equal(0, rest.RetiredIndexBytes);
            Assert.Equal(0, rest.QueuedWrites);
            Assert.Equal(0, rest.PendingDeliveryBytes);
        }
    }

    [Fact]
    public async Task At_the_points_the_gate_compares_both_variants_of_the_reference_hold_a_shared_text_as_one_instance()
    {
        var states = await sides.States;
        var probes = SharingProbes.All();

        // 16 Regions, 16 Sections, 64 permissions, and 16 keys and 16 values of the options.
        Assert.Equal(128, probes.Count);

        foreach (var point in new[] { states.AfterLoad, states.AfterChurn })
        {
            Assert.Equal(["String", "Utf8"], point.Sharing.Select(sharing => sharing.Side).Distinct());
            Assert.Equal(2 * probes.Count, point.Sharing.Count);

            foreach (var sharing in point.Sharing)
            {
                Assert.Equal(sharing.Probe.Text, sharing.Text);
                Assert.Equal(sharing.Side == "Utf8", sharing.Utf8Bytes);
                Assert.True(sharing.SameInstance, $"{point.Name}: {sharing.Side} holds {sharing.Probe} in two instances.");
            }
        }
    }

    private static string FixtureDigest() => ReferenceFixture.Digest(GeneratedRecords.Of(FixtureForms.Full).Records);

    // What the model finds for each range read of a point.
    private static IEnumerable<int> Ranges(SidePoint point) =>
        point.Requests.Select((read, index) => (read, index)).Where(pair => pair.read.Class == ReadClassEnum.Range).Select(pair => point.Expected[pair.index]);
}
