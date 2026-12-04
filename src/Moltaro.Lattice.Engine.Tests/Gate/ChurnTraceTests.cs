using System.Security.Cryptography;
using System.Text;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Fixture;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// The churn trace of the memory gate (RoundTripChurn): bounded and deterministic, it rewrites every root
// of the fixture at least once, deletes and recreates a fixed share of every type, every tenth root, moves
// the Dictionary values to other values of their sets and back, and ends at a logical state equal to the
// loaded fixture, so that the footprints after load and after the churn compare directly. The trace is
// applied to a plain model of the fixture (RecordModel), which also states that a side can apply every
// step: what is replaced or deleted exists, what is inserted does not, and no Unique index sees two equal
// values. The trace is walked once and what the tests need is kept, not the steps.
public sealed class ChurnTraceTests
{
    private static readonly string[] EntityTypes = ["User", "Group", "Role", "Setting"];

    private static readonly Lazy<Walk> Walked = new(() => WalkTrace());

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_churn_trace_ends_at_the_logical_state_of_the_loaded_fixture()
    {
        var walk = Walked.Value;

        Assert.Equal(ReferenceFixture.Digest(GeneratedRecords.Of(FixtureForms.Full).Records), walk.FinalDigest);

        foreach (var (entityType, count) in FixtureForms.Counts)
        {
            Assert.Equal(count, walk.FinalCounts[entityType]);
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_churn_trace_rewrites_every_root_of_every_type_with_other_values()
    {
        var walk = Walked.Value;

        foreach (var (entityType, count) in FixtureForms.Counts)
        {
            Assert.Equal(count, walk.Rewritten[entityType].Count);
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_churn_trace_deletes_and_recreates_every_tenth_root_of_every_type_with_its_fixture_values()
    {
        var walk = Walked.Value;

        foreach (var entityType in EntityTypes)
        {
            var records = GeneratedRecords.Of(FixtureForms.Full, entityType);
            var expected = records
                .Where((record, position) => (position + 1) % RoundTripChurn.DeletedEvery == 0)
                .Select(record => record[record.EntityType.Key.Name]!)
                .ToHashSet();

            Assert.Equal(records.Count / 10, expected.Count);
            Assert.True(expected.SetEquals(walk.Deleted[entityType]), $"The trace does not delete exactly every tenth {entityType}.");
            Assert.True(expected.SetEquals(walk.Recreated[entityType]), $"The trace does not recreate exactly the deleted {entityType} roots with their fixture values.");
        }
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_churn_trace_moves_every_Dictionary_value_to_another_value_of_its_set()
    {
        var walk = Walked.Value;

        Assert.Equal(FixtureForms.Counts["User"], walk.MovedRegions);
        Assert.Equal(FixtureForms.Counts["Setting"], walk.MovedSections);
        Assert.Equal(FixtureForms.Counts["Role"], walk.MovedPermissions);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_churn_trace_is_the_same_on_every_run()
    {
        Assert.Equal(Walked.Value.TraceDigest, WalkTrace().TraceDigest);
    }

    // Walks the trace of the fixture through a model and keeps what the tests assert.
    private static Walk WalkTrace()
    {
        var (schema, records) = GeneratedRecords.Of(FixtureForms.Full);
        var fixture = FixtureByKey(records);
        var model = new RecordModel();
        var walk = new Walk(EntityTypes);
        var regions = FixtureValues.Of.Regions;
        var sections = FixtureValues.Of.Sections;
        var permissions = records.Where(record => record.EntityType.Name == "Role")
            .SelectMany(record => (IEnumerable<string>)record["Permissions"]!)
            .ToHashSet(StringComparer.Ordinal);
        using var trace = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var step in RoundTripChurn.Steps(schema, records))
        {
            var original = fixture[(step.EntityType, step.Key)];

            trace.AppendData(Encoding.UTF8.GetBytes($"{step.Kind}|{step.EntityType}|{step.Key}|"));

            if (step.Record is { } record)
            {
                trace.AppendData(Encoding.UTF8.GetBytes(ReferenceFixture.Digest([record])));
            }

            var deletedBefore = walk.Deleted[step.EntityType].Contains(step.Key);

            model.Apply(step);

            switch (step.Kind)
            {
                case ChurnStepKindEnum.Replace when !RecordValues.Equal(original, step.Record!):
                    walk.Rewritten[step.EntityType].Add(step.Key);
                    walk.Observe(step.Record!, original, regions, sections, permissions);
                    break;
                case ChurnStepKindEnum.Delete:
                    walk.Deleted[step.EntityType].Add(step.Key);
                    break;
                case ChurnStepKindEnum.Insert when deletedBefore && RecordValues.Equal(original, step.Record!):
                    walk.Recreated[step.EntityType].Add(step.Key);
                    break;
            }
        }

        walk.FinalDigest = model.Digest();

        foreach (var entityType in EntityTypes)
        {
            walk.FinalCounts[entityType] = model.Count(entityType);
        }

        walk.TraceDigest = Convert.ToHexStringLower(trace.GetHashAndReset());

        return walk;
    }

    private static Dictionary<(string, object), LatticeRecord> FixtureByKey(IEnumerable<LatticeRecord> records) =>
        records.ToDictionary(record => (record.EntityType.Name, record[record.EntityType.Key.Name]!));

    // What one walk of the trace showed.
    private sealed class Walk(string[] entityTypes)
    {
        // The roots a Replace wrote with values other than the fixture's, by type.
        public Dictionary<string, HashSet<object>> Rewritten { get; } = entityTypes.ToDictionary(name => name, _ => new HashSet<object>());

        public Dictionary<string, HashSet<object>> Deleted { get; } = entityTypes.ToDictionary(name => name, _ => new HashSet<object>());

        // The deleted roots inserted again with exactly their fixture values, by type.
        public Dictionary<string, HashSet<object>> Recreated { get; } = entityTypes.ToDictionary(name => name, _ => new HashSet<object>());

        public Dictionary<string, int> FinalCounts { get; } = [];

        public string FinalDigest { get; set; } = "";

        public string TraceDigest { get; set; } = "";

        // How many users, settings and roles a Replace gave another value of the Dictionary set of Region,
        // Section and the permissions; each root is counted once.
        public int MovedRegions => _movedRegions.Count;

        public int MovedSections => _movedSections.Count;

        public int MovedPermissions => _movedPermissions.Count;

        private readonly HashSet<object> _movedRegions = [];

        private readonly HashSet<object> _movedSections = [];

        private readonly HashSet<object> _movedPermissions = [];

        public void Observe(LatticeRecord written, LatticeRecord original, HashSet<string> regions, HashSet<string> sections, HashSet<string> permissions)
        {
            var key = written[written.EntityType.Key.Name]!;

            switch (written.EntityType.Name)
            {
                case "User" when Moved((string)written["Region"]!, (string)original["Region"]!, regions):
                    _movedRegions.Add(key);
                    break;
                case "Setting" when Moved((string)written["Section"]!, (string)original["Section"]!, sections):
                    _movedSections.Add(key);
                    break;
                case "Role":
                    var members = ((IEnumerable<string>)written["Permissions"]!).ToHashSet(StringComparer.Ordinal);
                    var before = ((IEnumerable<string>)original["Permissions"]!).ToHashSet(StringComparer.Ordinal);

                    if (members.Count == before.Count && !members.SetEquals(before) && members.IsSubsetOf(permissions))
                    {
                        _movedPermissions.Add(key);
                    }

                    break;
            }
        }

        private static bool Moved(string written, string original, HashSet<string> values) =>
            !string.Equals(written, original, StringComparison.Ordinal) && values.Contains(written);
    }
}
