using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate.Workload;

// The write trace of the reference fixture (docs/design/milestone-1-engine-contract.md, "Reproducible
// first fixture"): one cycle is 40 single-root User partial assignments, 8 single-root Setting saves and
// one two-root User/Group write batch, 50 logical root changes in 49 calls, and its values alternate so
// that the writes are not no-ops. No cycle changes one root twice, so its calls can run concurrently in any
// order. Whether a change changes anything is decided by a plain model of the fixture (RecordModel), which
// the trace runs through from the fixture's state.
public sealed class WriteTraceTests
{
    // Cycles near the start; the ends of the passes of the walks of the settings and of the assigned
    // users; the cycle 2,439 and its neighbours, where a batch user walked down from the last identity
    // would meet the users the cycle assigns; and one cycle far into a long run.
    public static TheoryData<long> Cycles => new(0L, 1L, 1_249L, 1_250L, 2_438L, 2_439L, 2_440L, 2_499L, 2_500L, 1_000_003L);

    [Theory(Skip = GateHarness.NotBuilt)]
    [MemberData(nameof(Cycles))]
    public void One_cycle_is_50_logical_root_changes_in_49_calls(long cycle)
    {
        var calls = Trace().Cycle(cycle);

        Assert.Equal(49, calls.Count);
        Assert.Equal(50, calls.Sum(call => call.Changes.Count));

        var assignments = calls.Where(call => call.Kind == WriteCallKindEnum.UserAssignment).ToList();
        var saves = calls.Where(call => call.Kind == WriteCallKindEnum.SettingSave).ToList();
        var batch = Assert.Single(calls, call => call.Kind == WriteCallKindEnum.UserGroupBatch);

        Assert.Equal(40, assignments.Count);
        Assert.All(assignments, call =>
        {
            var change = Assert.Single(call.Changes);
            Assert.Equal(RootChangeKindEnum.Assign, change.Kind);
            Assert.Equal("User", change.EntityType);
        });

        Assert.Equal(8, saves.Count);
        Assert.All(saves, call =>
        {
            var change = Assert.Single(call.Changes);
            Assert.Equal(RootChangeKindEnum.Save, change.Kind);
            Assert.Equal("Setting", change.EntityType);
            Assert.Equal("Setting", change.Record!.EntityType.Name);
        });

        Assert.Equal(2, batch.Changes.Count);
        Assert.Equal(["Group", "User"], batch.Changes.Select(change => change.EntityType).Order(StringComparer.Ordinal));
        Assert.All(batch.Changes, change => Assert.Equal(RootChangeKindEnum.Assign, change.Kind));

        Assert.Equal(WriteTrace.CallsPerCycle, calls.Count);
        Assert.Equal(WriteTrace.ChangesPerCycle, calls.Sum(call => call.Changes.Count));
    }

    [Theory(Skip = GateHarness.NotBuilt)]
    [MemberData(nameof(Cycles))]
    public void No_cycle_changes_one_root_twice_so_its_calls_can_run_in_any_order(long cycle)
    {
        AssertDistinct(Trace(), cycle);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void No_cycle_of_a_whole_pass_of_the_longest_walk_changes_one_root_twice()
    {
        var trace = Trace();

        // The walk of the groups is the longest: 10,000 cycles; every other walk passes within it.
        for (var cycle = 0L; cycle < FixtureForms.Counts["Group"]; cycle++)
        {
            AssertDistinct(trace, cycle);
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Every_change_of_the_trace_changes_what_the_root_held_when_it_runs_from_the_fixture()
    {
        var trace = Trace();
        var model = new RecordModel();

        // Two passes of the walks of the assigned users and of the batch users, and four of the saved
        // settings: every value written and then every value written back.
        for (var cycle = 0L; cycle <= 5_000; cycle++)
        {
            foreach (var change in trace.Cycle(cycle).SelectMany(call => call.Changes))
            {
                Assert.True(model.Apply(change), $"Cycle {cycle} writes {change.EntityType} {change.Key} without changing it.");
            }
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Each_walk_writes_another_value_on_its_next_pass_and_the_first_again_on_the_pass_after()
    {
        var trace = Trace();

        // The passes of the four walks: 40 users a cycle, 8 settings a cycle, and in the batch the user
        // half a pass ahead of the assignments and one group a cycle.
        var passes = new Dictionary<(WriteCallKindEnum, string), long>
        {
            [(WriteCallKindEnum.UserAssignment, "User")] = FixtureForms.Counts["User"] / 40,
            [(WriteCallKindEnum.SettingSave, "Setting")] = FixtureForms.Counts["Setting"] / 8,
            [(WriteCallKindEnum.UserGroupBatch, "User")] = FixtureForms.Counts["User"] / 40,
            [(WriteCallKindEnum.UserGroupBatch, "Group")] = FixtureForms.Counts["Group"],
        };

        foreach (var cycle in new long[] { 0, 7, 1_234 })
        {
            foreach (var ((kind, entityType), pass) in passes)
            {
                var first = Change(trace, cycle, kind, entityType);
                var next = Change(trace, cycle + pass, kind, entityType);
                var after = Change(trace, cycle + 2 * pass, kind, entityType);

                Assert.Equal(first.Key, next.Key);
                Assert.Equal(first.Key, after.Key);
                Assert.False(SameValue(first, next), $"{kind} of {entityType} {first.Key} writes the same value on two passes in a row.");
                Assert.True(SameValue(first, after), $"{kind} of {entityType} {first.Key} does not write its first value again two passes on.");
            }
        }
    }

    private static WriteTrace Trace()
    {
        var (schema, records) = GeneratedRecords.Of(FixtureForms.Full);

        return new WriteTrace(schema, records);
    }

    private static void AssertDistinct(WriteTrace trace, long cycle)
    {
        var roots = trace.Cycle(cycle).SelectMany(call => call.Changes).Select(change => (change.EntityType, change.Key)).ToList();

        Assert.True(roots.Count == roots.Distinct().Count(), $"Cycle {cycle} changes one root twice.");
    }

    // The change to the entity type made by the first call of the kind in the cycle.
    private static RootChange Change(WriteTrace trace, long cycle, WriteCallKindEnum kind, string entityType) =>
        trace.Cycle(cycle).First(call => call.Kind == kind).Changes.Single(change => change.EntityType == entityType);

    private static bool SameValue(RootChange left, RootChange right) =>
        left.Record is { } saved
            ? RecordValues.Equal(saved, right.Record!)
            : left.Field == right.Field && Equals(left.Value, right.Value);
}
