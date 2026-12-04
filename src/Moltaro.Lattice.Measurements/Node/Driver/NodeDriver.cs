using System.Globalization;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Host;
using Moltaro.Lattice.Measurements.Machine;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node.Reports;
using Moltaro.Lattice.Measurements.Node.Runs;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Report;
using Moltaro.Lattice.Measurements.Sides;

namespace Moltaro.Lattice.Measurements.Node.Driver;

// The driver of the single-node runs, on the host: it reads the manifest, records the host and its Docker
// engine for the report, publishes the program for the manifest's runtime identifier, builds the image of
// the node tagged with the commit on the base image the manifest names, which is present locally and
// never pulled, checks the machine before every container of a gate run,
// runs every side in a container of its own with the manifest's limits, one container at a time, and
// collects the reports from a folder under .local mounted into each. It issues no read and no write
// itself. It runs from src, where the project of the program and .local are.
//
// The order of a run is the manifest's: the memory runs, a round at a time, each round the engine, then
// the String variant, then the Utf8 variant of the reference; then the latency runs of the engine; then
// the scaling in one container. A smoke run takes the manifest's base image, limits, settings of the
// garbage collector, rates and bounds, but one memory run, one latency run and one round of the scaling,
// all short, and never prints a figure. A gate run starts only on the base image whose Id the manifest
// records and from a committed tree, so that the tag of the image names what it holds.
//
// No figure is left readable before it is released: the driver deletes the report of each node as soon
// as it has read it, unless the figures of a gate run were released, and the report of the invocation
// prints them withheld.
internal static class NodeDriver
{
    // The label every container of the runs carries, by which the check of the machine tells them from
    // foreign ones.
    public const string RunLabel = "moltaro.lattice.node";

    // The name of the node's image; its tag is the commit it was built from.
    private const string ImageName = "moltaro-lattice-node";

    // The sides of the memory gate, in the order of a round.
    private static readonly string[] Sides = [EngineSide.SideName, nameof(TextVariantEnum.String), nameof(TextVariantEnum.Utf8)];

    // Why a run of the kind given cannot start under the manifest, or null when the manifest allows it.
    // One rule for both kinds: a run is refused under a manifest that does not state every setting of
    // NodeSettings, the virtual machine, the base image, the limits of the container, the thresholds of
    // the check of the machine, the load and the runs among them, since the driver reads every one of
    // them. A gate run is refused as well until the owner has approved the manifest; a smoke run, whose
    // figures are never printed, runs without the approval.
    public static string? Refusal(RunManifest manifest, NodeRunKindEnum kind)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var settings = NodeSettings.Read(manifest, out var missing);

        if (settings is null)
        {
            return $"The manifest {manifest.Name} does not state {missing}; a run needs every setting of the single-node runs.";
        }

        return kind == NodeRunKindEnum.Smoke || settings.Approved
            ? null
            : $"The owner has not approved the manifest {manifest.Name}; a gate run needs the approval it records.";
    }

    // Whether the reports of the nodes of a run of the kind given are kept: only for a gate run whose
    // figures are released.
    public static bool KeepsReports(NodeRunKindEnum kind, bool releaseFigures) => kind == NodeRunKindEnum.Gate && releaseFigures;

    // The name of the folder of an invocation of the kind given, started at the time given: the kind in
    // lowercase and the time in UTC to the second.
    public static string FolderName(NodeRunKindEnum kind, DateTimeOffset started) =>
        $"{kind.ToString().ToLowerInvariant()}-{started.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";

    // Why a gate run cannot use the image of the node, or null when it can: the base image present on the
    // machine has to be the one whose Id the manifest records, and the working tree has to be committed,
    // so that the tag of the image names what it holds.
    public static string? ImageRefusal(NodeSettings settings, string baseImageId, bool dirty)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(baseImageId);

        if (baseImageId != settings.BaseId)
        {
            return $"The base image {settings.BaseImage} on this machine is {baseImageId}, not {settings.BaseId}, which the manifest records; a gate run needs the recorded one.";
        }

        return dirty ? "The working tree has changes that are not committed; a gate run needs an image whose tag names the commit it holds." : null;
    }

    // The arguments of docker that build the node's image, tagged as given, on the manifest's base image
    // passed as BASE, which it never pulls, from the Dockerfile of the program, with the published program
    // given as the context of the build.
    public static IReadOnlyList<string> BuildArguments(NodeSettings settings, string image, string publishFolder)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(publishFolder);

        return
        [
            "build",
            "--pull=false",
            "--build-arg",
            $"BASE={settings.BaseImage}",
            "--file",
            Path.Combine("Moltaro.Lattice.Measurements", "Dockerfile"),
            "--tag",
            image,
            publishFolder,
        ];
    }

    // The arguments of docker that run one node of the image given with the manifest's limits: --cpus,
    // --memory and --memory-swap from the limits, the settings of the garbage collector as variables of the
    // environment, the folder given mounted for the report, the label of this run, then the image and the
    // arguments of the program inside it.
    public static IReadOnlyList<string> RunArguments(NodeSettings settings, string image, string reportFolder,
        IReadOnlyList<string> programArguments)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(reportFolder);
        ArgumentNullException.ThrowIfNull(programArguments);

        var arguments = new List<string>
        {
            "run",
            "--rm",
            "--pull",
            "never",
            "--cpus",
            settings.Limits.Cpus.ToString(CultureInfo.InvariantCulture),
            "--memory",
            settings.Limits.MemoryBytes.ToString(CultureInfo.InvariantCulture),
            "--memory-swap",
            settings.Limits.MemorySwapBytes.ToString(CultureInfo.InvariantCulture),
            "--label",
            RunLabel,
            "--volume",
            $"{reportFolder}:{NodeProgram.ReportMount}",
        };

        foreach (var (name, value) in settings.GcSettings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            arguments.Add("--env");
            arguments.Add($"{name}={value}");
        }

        arguments.Add(image);
        arguments.AddRange(programArguments);

        return arguments;
    }

    // The report of the runs of the kind given, which begins with the kind. Figures are printed only for
    // a gate run whose figures were released; a smoke run never prints one.
    public static IReadOnlyList<string> Report(GateResults results, NodeRunKindEnum kind, bool releaseFigures) =>
        [$"{kind} run", .. GateReport.Render(results, releaseFigures && kind == NodeRunKindEnum.Gate)];

    // Makes the runs of the kind given under the manifest and returns the report. A manifest that Refusal
    // does not allow is refused with RunRefusedException; a gate run whose image ImageRefusal does not allow
    // fails with InvalidOperationException before anything runs. The report of the invocation is written
    // into a folder of its own under .local/node/reports, named by the kind and the time. A run that fails,
    // or that a container does not complete in its time, fails the whole invocation: a figure is never
    // reported from part of the runs. A check of the machine that refuses stops the runs, and the report
    // then holds the checks and no figure.
    public static async Task<IReadOnlyList<string>> RunAsync(RunManifest manifest, NodeRunKindEnum kind, bool releaseFigures,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (Refusal(manifest, kind) is { } refusal)
        {
            throw new RunRefusedException(refusal);
        }

        // Refusal has read every setting.
        var settings = NodeSettings.Read(manifest, out _)!;
        var gate = kind == NodeRunKindEnum.Gate;
        var keepReports = KeepsReports(kind, releaseFigures);

        if (!gate)
        {
            settings = Smoke(settings);
        }

        // The host first: it fails on a platform the check of the machine cannot read, before the build.
        var host = await HostReadings.DescribeAsync(cancellationToken);
        var image = await BuildImageAsync(settings, gate, cancellationToken);
        var folder = Path.GetFullPath(Path.Combine(".local", "node", "reports", FolderName(kind, DateTimeOffset.UtcNow)));
        var checks = new List<MachineVerdict>();
        var observed = new List<ObservedConditions>();

        Directory.CreateDirectory(folder);

        // Before every container of a gate run: whether the machine is quiet enough to start it.
        async Task<bool> AdmittedAsync()
        {
            if (!gate)
            {
                return true;
            }

            var readings = await HostReadings.ReadAsync(settings.Thresholds, image, cancellationToken);

            // One node runs at a time, so the limits the machine has to hold are those of one container.
            checks.Add(MachineCheck.Decide(readings, settings.Thresholds, settings.Limits.MemoryBytes));

            return checks[^1].Admitted;
        }

        IReadOnlyList<string> Refused() =>
            Finish(folder, Report(new GateResults(manifest.Name, manifest.Text, image, host, checks, observed, [], [], []), kind, releaseFigures));

        // Runs one node and takes its report, which is deleted unless it is to be kept: once read, when it
        // does not read, and when the node failed or ran out of its time after writing it.
        async Task<T> NodeAsync<T>(IReadOnlyList<string> programArguments, string file, TimeSpan runTime)
        {
            var path = Path.Combine(folder, file);

            try
            {
                await RunNodeAsync(settings, image, folder, programArguments, runTime, cancellationToken);
            }
            catch
            {
                NodeJson.Drop(path, keepReports);
                throw;
            }

            var report = NodeJson.Take<NodeReport<T>>(path, keepReports);

            observed.Add(report.Observed);

            return report.Result;
        }

        var footprints = new List<SideFootprint>();
        var totals = new List<(string Side, FootprintPhaseEnum Phase, ProcessTotals Totals)>();

        for (var round = 1; round <= settings.MemoryRuns; round++)
        {
            foreach (var side in Sides)
            {
                if (!await AdmittedAsync())
                {
                    return Refused();
                }

                var file = $"memory-{round}-{side}.json";
                var report = await NodeAsync<MemoryReport>(NodeProgram.MemoryArguments(settings, side, file), file, TimeSpan.Zero);

                foreach (var point in report.Points)
                {
                    footprints.Add(point.Footprint(report.Side));
                    totals.Add((report.Side, point.Phase, point.Totals));
                }
            }
        }

        var latencies = new List<LatencyRunResult>();

        for (var run = 1; run <= settings.LatencyRuns; run++)
        {
            if (!await AdmittedAsync())
            {
                return Refused();
            }

            var file = $"latency-{run}.json";

            latencies.Add(await NodeAsync<LatencyRunResult>(NodeProgram.LatencyArguments(settings, file), file, settings.WarmUp + settings.Duration));
        }

        if (!await AdmittedAsync())
        {
            return Refused();
        }

        var scalingTime = (settings.ScalingWarmUp + settings.ScalingDuration) * settings.ScalingThreads.Count * settings.ScalingRounds;
        var scaling = await NodeAsync<ScalingReport>(NodeProgram.ScalingArguments(settings, "scaling.json"), "scaling.json", scalingTime);
        var results = new GateResults(manifest.Name, manifest.Text, image, host, checks, observed, footprints, latencies, scaling.Points);

        return Finish(folder,
        [
            .. Report(results, kind, releaseFigures),
            "",
            .. GateReport.RenderTotals(totals, keepReports),
        ]);
    }

    // The settings of a smoke run: the manifest's base image, limits, settings of the garbage collector,
    // rates and bounds, one memory run, one short latency run, and one short round of the scaling at two
    // numbers of readers. The manifest states these durations beside its own (Purpose).
    private static NodeSettings Smoke(NodeSettings settings) => settings with
    {
        WarmUp = TimeSpan.FromSeconds(5),
        Duration = TimeSpan.FromSeconds(10),
        LatencyRuns = 1,
        MemoryRuns = 1,
        ScalingThreads = [1, 2],
        ScalingWarmUp = TimeSpan.FromSeconds(1),
        ScalingDuration = TimeSpan.FromSeconds(3),
        ScalingRounds = 1,
    };

    // Publishes the program for the manifest's runtime identifier and builds the node's image on the
    // manifest's base image, tagged with the commit of the working tree, marked dirty when the tree has
    // changes that are not committed.
    // Returns the tag. The base image is never pulled: without it the run fails. A gate run is refused
    // before the build when ImageRefusal does not allow the image.
    private static async Task<string> BuildImageAsync(NodeSettings settings, bool gate, CancellationToken cancellationToken)
    {
        var commit = (await HostCommands.RunAsync("git", ["rev-parse", "HEAD"], cancellationToken)).Trim();
        var dirty = (await HostCommands.RunAsync("git", ["status", "--porcelain"], cancellationToken)).Length > 0;
        var baseId = (await HostCommands.RunAsync("docker", ["image", "inspect", "--format", "{{.Id}}", settings.BaseImage], cancellationToken)).Trim();

        if (gate && ImageRefusal(settings, baseId, dirty) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        var image = $"{ImageName}:{commit}{(dirty ? "-dirty" : "")}";
        var publish = Path.GetFullPath(Path.Combine(".local", "node", "publish"));

        if (Directory.Exists(publish))
        {
            Directory.Delete(publish, recursive: true);
        }

        await HostCommands.RunAsync("dotnet",
            ["publish", "Moltaro.Lattice.Measurements", "-c", "Release", "-r", settings.RuntimeIdentifier, "--self-contained", "false", "-p:UseAppHost=false", "-o", publish],
            cancellationToken);
        await HostCommands.RunAsync("docker", BuildArguments(settings, image, publish), cancellationToken);

        return image;
    }

    // Runs one node to its end. A node that does not end within the time its run is set to take and the
    // manifest's allowance for loading is ended, with every container of the runs, and the run fails.
    private static async Task RunNodeAsync(NodeSettings settings, string image, string folder, IReadOnlyList<string> programArguments,
        TimeSpan runTime, CancellationToken cancellationToken)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        bound.CancelAfter(runTime + settings.LoadAllowance);

        try
        {
            await HostCommands.RunAsync("docker", RunArguments(settings, image, folder, programArguments), bound.Token);
        }
        catch (OperationCanceledException)
        {
            var running = await HostCommands.RunAsync("docker", ["ps", "--quiet", "--filter", $"label={RunLabel}"], CancellationToken.None);

            foreach (var container in running.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                await HostCommands.RunAsync("docker", ["rm", "--force", container], CancellationToken.None);
            }

            throw;
        }
    }

    // Writes the report into the folder of the invocation and returns it.
    private static IReadOnlyList<string> Finish(string folder, IReadOnlyList<string> report)
    {
        File.WriteAllLines(Path.Combine(folder, "report.txt"), report);

        return report;
    }
}
