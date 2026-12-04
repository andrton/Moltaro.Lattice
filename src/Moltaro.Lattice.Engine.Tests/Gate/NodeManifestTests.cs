using System.Text.Json.Nodes;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// The manifest of the single-node runs is the one source of the limits of the node's container and of the
// thresholds of the check of the machine: the driver reads them from it and refuses a gate run under a
// manifest that lacks them, or that the owner has not approved (docs/work/epic-1/acceptance.md, rules for
// every measurement). The committed manifest is a draft, so it admits a smoke run and refuses a gate run.
public sealed class NodeManifestTests
{
    private const string SingleNode = "single-node";

    [Theory(Skip = GateHarness.NotBuilt)]
    [InlineData(nameof(NodeRunKindEnum.Gate))]
    [InlineData(nameof(NodeRunKindEnum.Smoke))]
    public void A_run_is_refused_under_a_manifest_without_the_limits_of_the_container(string kind)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = "approved for this test";
            json.Remove("Node");
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, Enum.Parse<NodeRunKindEnum>(kind)));
    }

    [Theory(Skip = GateHarness.NotBuilt)]
    [InlineData("MemoryBytes")]
    [InlineData("MemorySwapBytes")]
    [InlineData("Cpus")]
    public void A_gate_run_is_refused_under_a_manifest_that_lacks_one_limit(string limit)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = "approved for this test";
            json["Node"]!.AsObject().Remove(limit);
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void A_gate_run_is_refused_under_a_manifest_without_the_thresholds_of_the_check_of_the_machine()
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = "approved for this test";
            json.Remove("MachineCheck");
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
        Assert.Null(NodeDriver.Refusal(manifest, NodeRunKindEnum.Smoke));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void A_gate_run_is_refused_under_a_manifest_of_the_development_runs()
    {
        var manifest = RunManifest.Find("development-5")!;

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Smoke));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_committed_draft_admits_a_smoke_run_and_refuses_a_gate_run_until_the_owner_approves_it()
    {
        var draft = RunManifest.Find(SingleNode);

        Assert.NotNull(draft);
        Assert.Null(NodeDriver.Refusal(draft, NodeRunKindEnum.Smoke));
        Assert.NotNull(NodeDriver.Refusal(draft, NodeRunKindEnum.Gate));

        var approved = Edited(json => json["Approved"] = "approved for this test");

        Assert.Null(NodeDriver.Refusal(approved, NodeRunKindEnum.Gate));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_committed_draft_states_the_limits_the_thresholds_and_the_load_of_decision_O11()
    {
        var settings = NodeSettings.Read(RunManifest.Find(SingleNode)!, out var missing);

        Assert.Null(missing);
        Assert.NotNull(settings);
        Assert.False(settings.Approved);

        Assert.True(settings.Limits.Cpus > 0);
        Assert.True(settings.Limits.MemoryBytes > 0);
        Assert.Equal(settings.Limits.MemoryBytes, settings.Limits.MemorySwapBytes);

        Assert.True(settings.Thresholds.MemoryMarginBytes > 0);
        Assert.True(settings.Thresholds.QuietWindow > TimeSpan.Zero);
        Assert.True(settings.Thresholds.SampleInterval > TimeSpan.Zero);
        Assert.InRange(settings.Thresholds.MostProcessorUtilization, 0.01, 0.99);

        Assert.Equal(10_000, settings.OfferedReadsPerSecond);
        Assert.True(settings.OfferedViewsPerSecond > 0);
        Assert.Equal(16, settings.WriteCallers);
        Assert.Equal(TimeSpan.FromMinutes(2), settings.WarmUp);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Duration);
        Assert.Equal([1, 2, 4, 8], settings.ScalingThreads);
    }

    // The committed single-node manifest with the edit given, as a manifest that is no file.
    private static RunManifest Edited(Action<JsonObject> edit)
    {
        var json = JsonNode.Parse(RunManifest.Find(SingleNode)!.Text)!.AsObject();
        edit(json);

        return RunManifest.FromText(SingleNode + "-edited", json.ToJsonString());
    }
}
