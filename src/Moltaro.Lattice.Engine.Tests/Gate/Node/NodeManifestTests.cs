using System.Globalization;
using System.Text.Json.Nodes;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// The manifest of the single-node runs is the one source of the limits of the node's container, of the
// thresholds of the check of the machine and of the load: the driver reads them from it, builds the
// arguments of each container from it, and refuses a gate run under a manifest that lacks any of them or
// that the owner has not approved (docs/design/performance-requirements.md, "Accepted measurement
// conditions": the thresholds and the limits are written into the run manifest, which the owner approves
// before the first gate run). The tests edit a copy of the committed manifest, so that its approval
// changes none of them.
public sealed class NodeManifestTests
{
    private const string SingleNode = "single-node";

    private const string Approval = "approved for this test";

    [Theory(Skip = GateHarness.NotBuilt)]
    [InlineData(nameof(NodeRunKindEnum.Gate))]
    [InlineData(nameof(NodeRunKindEnum.Smoke))]
    public void A_run_is_refused_under_a_manifest_without_the_limits_of_the_container(string kind)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json.Remove("Node");
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, Enum.Parse<NodeRunKindEnum>(kind)));
    }

    [Theory(Skip = GateHarness.NotBuilt)]
    [InlineData("Cpus")]
    [InlineData("MemoryBytes")]
    public void A_gate_run_is_refused_under_a_manifest_that_lacks_one_limit(string limit)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json["Node"]!.AsObject().Remove(limit);
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
    }

    [Theory(Skip = GateHarness.NotBuilt)]
    [InlineData("MachineCheck")]
    [InlineData("Load")]
    [InlineData("Runs")]
    [InlineData("GcSettings")]
    [InlineData("Virtualization")]
    public void A_gate_run_is_refused_under_a_manifest_without_a_section_the_driver_reads(string section)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json.Remove(section);
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void A_smoke_run_needs_the_limits_and_nothing_else_of_the_manifest()
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = null;
            json.Remove("MachineCheck");
        });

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
    public void A_gate_run_is_refused_until_the_manifest_records_the_owners_approval()
    {
        var unapproved = Edited(json => json["Approved"] = null);
        var approved = Edited(json => json["Approved"] = Approval);

        Assert.NotNull(NodeDriver.Refusal(unapproved, NodeRunKindEnum.Gate));
        Assert.Null(NodeDriver.Refusal(unapproved, NodeRunKindEnum.Smoke));
        Assert.Null(NodeDriver.Refusal(approved, NodeRunKindEnum.Gate));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_committed_manifest_states_the_virtual_machine_the_limits_the_thresholds_and_the_load_of_decision_O11()
    {
        var settings = NodeSettings.Read(RunManifest.Find(SingleNode)!, out var missing);

        Assert.Null(missing);
        Assert.NotNull(settings);

        Assert.Contains("WSL2", settings.Virtualization, StringComparison.Ordinal);
        Assert.True(settings.Limits.Cpus > 0);
        Assert.True(settings.Limits.MemoryBytes > 0);
        Assert.Equal(settings.Limits.MemoryBytes, settings.Limits.MemorySwapBytes);
        Assert.Equal("0", settings.GcSettings["DOTNET_gcServer"]);

        Assert.True(settings.Thresholds.MemoryMarginBytes > 0);
        Assert.True(settings.Thresholds.QuietWindow > TimeSpan.Zero);
        Assert.True(settings.Thresholds.SampleInterval > TimeSpan.Zero);
        Assert.InRange(settings.Thresholds.MostProcessorUtilization, 0.01, 0.99);

        Assert.Equal(10_000, settings.OfferedReadsPerSecond);
        Assert.True(settings.ReaderThreads > 0);
        Assert.True(settings.OfferedViewsPerSecond > 0);
        Assert.Equal(4, settings.WriteCyclesPerSecond);
        Assert.Equal(16, settings.WriteCallers);
        Assert.Equal(TimeSpan.FromMinutes(2), settings.WarmUp);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Duration);
        Assert.True(settings.LatencyRuns > 0);
        Assert.True(settings.MemoryRuns > 0);
        Assert.Equal([1, 2, 4, 8], settings.ScalingThreads);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_driver_builds_the_limits_of_a_container_from_the_manifest()
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json["Node"]!["Cpus"] = 3;
            json["Node"]!["MemoryBytes"] = 1L << 30;
        });
        var settings = NodeSettings.Read(manifest, out _)!;

        var arguments = NodeDriver.RunArguments(settings, "lattice-node:test", "/reports", ["node", "engine"]).ToList();

        Assert.Equal("3", After(arguments, "--cpus"));
        Assert.Equal((1L << 30).ToString(CultureInfo.InvariantCulture), After(arguments, "--memory"));
        Assert.Equal((1L << 30).ToString(CultureInfo.InvariantCulture), After(arguments, "--memory-swap"));

        // The image comes after every option of docker and before the arguments of the program.
        var image = arguments.IndexOf("lattice-node:test");
        Assert.True(image > arguments.IndexOf("--memory-swap"));
        Assert.Equal(["node", "engine"], arguments.Skip(image + 1));
    }

    // The committed single-node manifest with the edit given, as a manifest that is no file.
    private static RunManifest Edited(Action<JsonObject> edit)
    {
        var json = JsonNode.Parse(RunManifest.Find(SingleNode)!.Text)!.AsObject();
        edit(json);

        return RunManifest.FromText(SingleNode + "-edited", json.ToJsonString());
    }

    // The argument that follows an option.
    private static string After(List<string> arguments, string option)
    {
        var index = arguments.IndexOf(option);
        Assert.True(index >= 0 && index + 1 < arguments.Count, $"The arguments have no {option} with a value.");

        return arguments[index + 1];
    }
}
