using System.Globalization;
using System.Text.Json.Nodes;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node.Driver;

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

    // The sections of the manifest the driver reads, every one of them for both kinds of run.
    public static MatrixTheoryData<string, string> KindsAndSections { get; } = new(
        [nameof(NodeRunKindEnum.Gate), nameof(NodeRunKindEnum.Smoke)],
        ["Node", "MachineCheck", "Load", "Runs", "GcSettings", "Virtualization", "Image"]);

    [Theory]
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

    // One rule for both kinds: a run needs every section the driver reads. A gate run is given the
    // approval and a smoke run is not, as each would be started.
    [Theory]
    [MemberData(nameof(KindsAndSections))]
    public void A_run_of_either_kind_is_refused_under_a_manifest_without_a_section_the_driver_reads(string kind, string section)
    {
        var runKind = Enum.Parse<NodeRunKindEnum>(kind);
        var manifest = Edited(json =>
        {
            json["Approved"] = runKind == NodeRunKindEnum.Gate ? Approval : null;
            json.Remove(section);
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, runKind));
    }

    [Fact]
    public async Task A_refused_run_ends_with_its_refusal_before_anything_runs()
    {
        var unapproved = Edited(json => json["Approved"] = null);

        await Assert.ThrowsAsync<RunRefusedException>(() => NodeDriver.RunAsync(unapproved, NodeRunKindEnum.Gate, releaseFigures: false, CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    public void The_bound_of_the_collections_that_settle_the_heap_is_refused_under_two(int mostCollections)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json["Runs"]!["MostSettleCollections"] = mostCollections;
        });

        Assert.False(string.IsNullOrWhiteSpace(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate)));
    }

    [Fact]
    public void A_gate_run_is_refused_under_a_manifest_of_the_development_runs()
    {
        var manifest = RunManifest.Find("development-5")!;

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Smoke));
    }

    [Fact]
    public void A_gate_run_is_refused_until_the_manifest_records_the_owners_approval()
    {
        var unapproved = Edited(json => json["Approved"] = null);
        var approved = Edited(json => json["Approved"] = Approval);

        Assert.NotNull(NodeDriver.Refusal(unapproved, NodeRunKindEnum.Gate));
        Assert.Null(NodeDriver.Refusal(unapproved, NodeRunKindEnum.Smoke));
        Assert.Null(NodeDriver.Refusal(approved, NodeRunKindEnum.Gate));
    }

    [Fact]
    public void The_committed_manifest_states_the_virtual_machine_the_limits_the_thresholds_and_the_load_of_decision_O11()
    {
        var settings = NodeSettings.Read(RunManifest.Find(SingleNode)!, out var missing);

        Assert.Null(missing);
        Assert.NotNull(settings);

        Assert.Contains("Docker Engine native", settings.Virtualization, StringComparison.Ordinal);
        Assert.Equal("linux-arm64", settings.RuntimeIdentifier);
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

    [Fact]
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

    [Fact]
    public void The_driver_builds_the_image_on_the_manifests_base_image_without_pulling_it()
    {
        var settings = NodeSettings.Read(Edited(json => json["Approved"] = Approval), out _)!;
        var publish = Path.Combine("published", "node");

        var arguments = NodeDriver.BuildArguments(settings, "lattice-node:test", publish).ToList();

        Assert.Equal("build", arguments[0]);
        Assert.Contains("--pull=false", arguments);
        Assert.Equal($"BASE={settings.BaseImage}", After(arguments, "--build-arg"));
        Assert.Equal(Path.Combine("Moltaro.Lattice.Measurements", "Dockerfile"), After(arguments, "--file"));
        Assert.Equal("lattice-node:test", After(arguments, "--tag"));

        // The published program is the context of the build, the last argument.
        Assert.Equal(publish, arguments[^1]);
    }

    [Fact]
    public void A_gate_run_is_refused_when_the_samples_of_the_processor_are_not_shorter_than_the_quiet_window()
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json["MachineCheck"]!["QuietWindowSeconds"] = 2;
            json["MachineCheck"]!["SampleIntervalMilliseconds"] = 2_000;
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public void A_gate_run_is_refused_when_the_limit_of_the_utilization_is_one_or_more(double utilization)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json["MachineCheck"]!["MostProcessorUtilization"] = utilization;
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
    }

    [Theory]
    [InlineData("Load", "ScalingThreads", "[ 1, \"two\" ]")]
    [InlineData("Load", "OfferedReadsPerSecond", "\"many\"")]
    [InlineData("GcSettings", "DOTNET_gcServer", "0")]
    [InlineData("Load", "ScalingThreads", "{ \"one\": 1 }")]
    public void A_setting_of_the_wrong_type_is_refused_with_a_reason(string section, string setting, string value)
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json[section]![setting] = JsonNode.Parse(value);
        });

        Assert.False(string.IsNullOrWhiteSpace(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate)));
    }

    [Fact]
    public void A_gate_run_uses_only_the_base_image_the_manifest_records_and_a_committed_tree()
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json["Image"]!["BaseId"] = "sha256:recorded";
        });
        var settings = NodeSettings.Read(manifest, out _)!;

        Assert.Null(NodeDriver.ImageRefusal(settings, "sha256:recorded", dirty: false));
        Assert.NotNull(NodeDriver.ImageRefusal(settings, "sha256:another", dirty: false));
        Assert.NotNull(NodeDriver.ImageRefusal(settings, "sha256:recorded", dirty: true));
    }

    [Fact]
    public void A_run_is_refused_under_a_manifest_that_does_not_name_the_runtime_identifier_of_the_image()
    {
        var manifest = Edited(json =>
        {
            json["Approved"] = Approval;
            json["Image"]!.AsObject().Remove("RuntimeIdentifier");
        });

        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Gate));
        Assert.NotNull(NodeDriver.Refusal(manifest, NodeRunKindEnum.Smoke));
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
